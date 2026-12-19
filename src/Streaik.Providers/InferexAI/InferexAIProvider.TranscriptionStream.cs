using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.InferexAI;

internal sealed partial class InferexAIProvider : IStreamingTranscriptionProvider
{
    private static readonly HashSet<string> SocketControls = new(StringComparer.OrdinalIgnoreCase) { "model", "audio", "encoding" };
    private static readonly byte[] CommitAudio = "{\"type\":\"input_audio_buffer.commit\"}"u8.ToArray();

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var encoding = request.InputAudioFormat?.Type switch
        {
            "pcm" or "pcm16" or "audio/pcm" or "audio/L16" => "pcm_s16le", "audio/basic" => "mulaw",
            "pcm_s16le" or "mulaw" or "alaw" or "linear32" => request.InputAudioFormat.Type,
            _ => throw new ProviderRequestException("InferexAI streaming transcription requires raw PCM, mu-law, A-law or linear32, not a container file.", 422)
        };
        byte[] audio;
        try { audio = Convert.FromBase64String(request.Audio); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        if (audio.Length == 0 || encoding == "pcm_s16le" && audio.Length % 2 != 0 || encoding == "linear32" && audio.Length % 4 != 0)
            throw new ProviderRequestException("InferexAI requires complete raw audio samples.");

        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SocketControls);
        var sampleRate = request.InputAudioFormat?.Rate ?? (options.TryGetValue("sample_rate", out var rate)
            ? rate.ValueKind == JsonValueKind.Number && rate.TryGetDouble(out var hz) ? hz : 0 : 16000);
        if (sampleRate is not (8000 or 16000)) throw new ProviderRequestException("InferexAI sample_rate must be 8000 or 16000.");
        NativeMediaOptions.Set(options, "encoding", encoding);
        NativeMediaOptions.Set(options, "sample_rate", (int)sampleRate);
        NativeMediaOptions.Set(options, "model", request.Model);
        if (options.Remove("language_code", out var language)) options.TryAdd("language", language);
        var query = string.Join('&', options.Where(pair => pair.Value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            .Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value.ValueKind == JsonValueKind.String
                ? pair.Value.GetString()! : pair.Value.GetRawText())));

        var key = ApiKey();
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        socket.Options.CollectHttpResponseDetails = true;
        var url = new UriBuilder(new Uri(client.BaseAddress!, Transcriptions + "/stream")) { Scheme = "wss", Query = query };
        try { await socket.ConnectAsync(url.Uri, client, timeout.Token); }
        catch (WebSocketException) when ((int)socket.HttpStatusCode is >= 400 and < 600)
        { throw new ProviderRequestException("InferexAI rejected the transcription WebSocket upgrade.", (int)socket.HttpStatusCode); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        { throw new ProviderRequestException("InferexAI transcription WebSocket timed out.", 504); }

        var upload = SendAudioAsync(socket, audio, timeout);
        var finals = new List<TranscriptionFinalPart>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var events = new List<JsonElement>();
        var eventLength = 0L;
        try
        {
            yield return new TranscriptionStreamStartPart();
            while (true)
            {
                var (raw, bytes) = await ReceiveAsync();
                eventLength += bytes;
                if (eventLength > 8 * 1024 * 1024) throw new IOException("InferexAI transcription event limit exceeded.");
                var safe = NativeMediaOptions.SafeResult(raw, key);
                events.Add(safe);
                var kind = String(raw, "type");
                CheckError(raw, key);
                if (kind == "error") throw UpstreamError(raw, key);
                if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = safe };
                if (kind == "conversation.item.input_audio_transcription.delta")
                    yield return new TranscriptionDeltaPart { Id = String(raw, "item_id"),
                        Delta = String(raw, "delta") ?? throw new JsonException("InferexAI omitted transcript delta."), ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                else if (kind == "conversation.item.input_audio_transcription.completed")
                {
                    var id = String(raw, "item_id");
                    if (id is not null && !ids.Add(id)) continue;
                    var part = new TranscriptionFinalPart { Id = id,
                        Text = String(raw, "transcript") ?? throw new JsonException("InferexAI omitted final transcript."),
                        StartSecond = Number(raw, "start"), EndSecond = Number(raw, "end"), ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                    finals.Add(part);
                    yield return part;
                }
                else if (kind == "transcription_session.done")
                {
                    await upload;
                    ct.ThrowIfCancellationRequested();
                    var usage = Property(safe, "usage");
                    yield return new TranscriptionFinishPart
                    {
                        Text = string.Join(' ', finals.Select(part => part.Text)),
                        Segments = finals.Where(part => part.StartSecond.HasValue && part.EndSecond.HasValue).Select(part =>
                            new TranscriptionSegment { Text = part.Text, StartSecond = part.StartSecond!.Value, EndSecond = part.EndSecond!.Value }).ToArray(),
                        Usage = usage.ValueKind == JsonValueKind.Object ? usage.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : null,
                        ProviderMetadata = NativeMediaOptions.Metadata(Id, new { events })
                    };
                    yield break;
                }
                else yield return new TranscriptionResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow, Body = safe };
            }
        }
        finally
        {
            await timeout.CancelAsync();
            socket.Abort();
            try { await upload; }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException) { }
        }

        async Task<(JsonElement, int)> ReceiveAsync()
        {
            try { return await ReadEventAsync(socket, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                if (upload.IsFaulted) await upload;
                throw new ProviderRequestException("InferexAI streaming transcription timed out.", 504);
            }
        }
    }

    private static async Task SendAudioAsync(ClientWebSocket socket, byte[] audio, CancellationTokenSource timeout)
    {
        try
        {
            const int chunk = 32768;
            for (var offset = 0; offset < audio.Length; offset += chunk)
                await socket.SendAsync(audio.AsMemory(offset, Math.Min(chunk, audio.Length - offset)), WebSocketMessageType.Binary, true, timeout.Token);
            await socket.SendAsync(CommitAudio.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
        }
        catch { await timeout.CancelAsync(); throw; }
    }

    private static async Task<(JsonElement, int)> ReadEventAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var chunk = new byte[4096];
        using var body = new MemoryStream();
        while (true)
        {
            var read = await socket.ReceiveAsync(chunk.AsMemory(), ct);
            if (read.MessageType == WebSocketMessageType.Close) throw new IOException("InferexAI closed the socket before transcription_session.done.");
            if (read.MessageType != WebSocketMessageType.Text || body.Length + read.Count > 1024 * 1024)
                throw new IOException("Unexpected InferexAI transcription event.");
            body.Write(chunk, 0, read.Count);
            if (read.EndOfMessage) return (JsonSerializer.Deserialize<JsonElement>(body.GetBuffer().AsSpan(0, (int)body.Length)), (int)body.Length);
        }
    }
}
