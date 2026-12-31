using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class RimeProvider : ITranscriptionProvider, IStreamingTranscriptionProvider
{
    private const string TranscriptionModel = "stt";
    private const int AudioLimit = 16 * 1024 * 1024, AudioChunk = 32 * 1024;
    private static readonly Uri TranscriptionUrl = new("wss://stt.api.rime.ai/ws");
    private static readonly HashSet<string> TranscriptionReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "audio" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await audio.CopyToAsync(buffer, ct);
        var pcm = ToPcm(buffer.ToArray(), mediaType);
        var native = NativeMediaOptions.ReadScoped(Id, options, TranscriptionReserved);
        if (language is not null) native.TryAdd("language", JsonSerializer.SerializeToElement(language, Json));
        var text = new StringBuilder();
        JsonElement done = default;
        JsonElement? started = null;
        await foreach (var part in StreamTranscriptionAsync(model, pcm, native, false, ct))
            switch (part)
            {
                case TranscriptionResponseMetadataPart { Body: JsonElement body }:
                    started = body;
                    break;
                case TranscriptionErrorPart { Error: { } error }: throw new ProviderRequestException($"Rime transcription failed: {error}", 502);
                case TranscriptionFinishPart finish:
                    text.Append(finish.Text);
                    done = finish.ProviderMetadata![Id];
                    break;
            }
        return new()
        {
            Text = text.ToString(),
            DurationInSeconds = pcm.Length / 32000d,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, new { started, done })
        };
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.InputAudioFormat is not { Rate: 16_000, Type: "pcm" or "pcm16" or "audio/pcm" or "audio/pcm16" or "audio/L16" })
            throw new ProviderRequestException("Rime streaming transcription requires headerless 16 kHz mono signed PCM16 little-endian.", 422);
        byte[] audio;
        try { audio = Convert.FromBase64String(request.Audio); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        return StreamTranscriptionAsync(request.Model, audio, NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, TranscriptionReserved),
            request.IncludeRawChunks == true, ct);
    }

    private async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(string model, byte[] audio,
        Dictionary<string, JsonElement> options, bool raw, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Rime transcription uses model stt.", 422);
        if (audio.Length == 0 || audio.Length % 2 != 0) throw new ProviderRequestException("Rime requires complete, non-empty PCM16 samples.");
        if (audio.Length > AudioLimit) throw new ProviderRequestException("Rime accepts at most 16 MiB of audio per utterance.", 413);

        var start = StartMessage(options);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(130));
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        socket.Options.CollectHttpResponseDetails = true;
        try { await socket.ConnectAsync(TranscriptionUrl, client, lifetime.Token); }
        catch (WebSocketException) when ((int)socket.HttpStatusCode is >= 400 and < 600)
        { throw new ProviderRequestException("Rime rejected the transcription WebSocket upgrade.", (int)socket.HttpStatusCode); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lifetime.IsCancellationRequested)
        { throw new ProviderRequestException("Rime transcription WebSocket timed out.", 504); }

        var upload = SendTranscriptionAsync(socket, start, audio, lifetime);
        try
        {
            yield return new TranscriptionStreamStartPart();
            while (true)
            {
                var message = await ReceiveTranscriptionAsync(socket, ct, lifetime);
                var safe = NativeMediaOptions.SafeResult(message, key);
                if (raw) yield return new TranscriptionRawPart { RawValue = safe };
                if (Property(message, "started") is { ValueKind: JsonValueKind.Object })
                    yield return new TranscriptionResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow, Body = safe };
                else if (Property(message, "hypothesis") is { ValueKind: JsonValueKind.Object } hypothesis)
                    yield return new TranscriptionPartialPart { Text = String(hypothesis, "text") ?? "", ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                else if (Property(message, "delta") is { ValueKind: JsonValueKind.Object } delta)
                    yield return new TranscriptionDeltaPart { Delta = String(delta, "text") ?? "", ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                else if (Property(message, "done") is { ValueKind: JsonValueKind.Object } done)
                {
                    await upload;
                    yield return new TranscriptionFinishPart { Text = String(done, "text") ?? "", ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                    yield break;
                }
                else if (Property(message, "error").ValueKind == JsonValueKind.Object)
                {
                    yield return new TranscriptionErrorPart { Error = safe };
                    yield break;
                }
                else if (Property(message, "cancelled").ValueKind == JsonValueKind.Object)
                    throw new IOException("Rime cancelled the transcription.");
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            socket.Abort();
            try { await upload; }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException) { }
        }
    }

    private static Dictionary<string, JsonElement> StartMessage(Dictionary<string, JsonElement> options)
    {
        var start = new Dictionary<string, JsonElement>(options, StringComparer.Ordinal);
        var contract = NativeMediaOptions.StringOption(start, "outputContract")?.ToLowerInvariant() switch
        {
            null or "revised_hypotheses" or "hypotheses" or "streaming_output_contract_revised_hypotheses" => "STREAMING_OUTPUT_CONTRACT_REVISED_HYPOTHESES",
            "append_fragments" or "fragments" or "streaming_output_contract_append_fragments" => "STREAMING_OUTPUT_CONTRACT_APPEND_FRAGMENTS",
            _ => throw new ProviderRequestException("Rime outputContract must be revised hypotheses or append fragments.", 422)
        };
        NativeMediaOptions.Set(start, "outputContract", contract);
        if (NativeMediaOptions.StringOption(start, "mode") is { } mode && !mode.StartsWith("TRANSCRIPTION_MODE_", StringComparison.Ordinal))
            NativeMediaOptions.Set(start, "mode", "TRANSCRIPTION_MODE_" + mode.ToUpperInvariant());
        if (contract.EndsWith("APPEND_FRAGMENTS", StringComparison.Ordinal) && NativeMediaOptions.StringOption(start, "language") is not { Length: > 0 })
            throw new ProviderRequestException("Rime append fragments require a language.", 422);
        return start;
    }

    private static async Task SendTranscriptionAsync(ClientWebSocket socket, Dictionary<string, JsonElement> start, byte[] audio, CancellationTokenSource lifetime)
    {
        try
        {
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { start }, Json), WebSocketMessageType.Text, true, lifetime.Token);
            for (var offset = 0; offset < audio.Length; offset += AudioChunk)
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { audio = Convert.ToBase64String(audio, offset, Math.Min(AudioChunk, audio.Length - offset)) }, Json),
                    WebSocketMessageType.Text, true, lifetime.Token);
            await socket.SendAsync("{\"end\":{}}"u8.ToArray(), WebSocketMessageType.Text, true, lifetime.Token);
        }
        catch { await lifetime.CancelAsync(); throw; }
    }

    private static async Task<JsonElement> ReceiveTranscriptionAsync(ClientWebSocket socket, CancellationToken ct, CancellationTokenSource lifetime)
    {
        var chunk = new byte[4096];
        using var body = new MemoryStream();
        try
        {
            while (true)
            {
                var read = await socket.ReceiveAsync(chunk.AsMemory(), lifetime.Token);
                if (read.MessageType == WebSocketMessageType.Close) throw new IOException("Rime closed the stream without a terminal event.");
                if (read.MessageType != WebSocketMessageType.Text || body.Length + read.Count > 2 * 1024 * 1024)
                    throw new IOException("Unexpected Rime transcription message.");
                body.Write(chunk, 0, read.Count);
                if (read.EndOfMessage) return JsonSerializer.Deserialize<JsonElement>(body.GetBuffer().AsSpan(0, (int)body.Length));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lifetime.IsCancellationRequested)
        { throw new ProviderRequestException("Rime streaming transcription timed out.", 504); }
    }

    // The WebSocket accepts only headerless 16 kHz mono PCM16.
    private static byte[] ToPcm(byte[] data, string mediaType)
    {
        var type = mediaType.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (type is "audio/l16" or "audio/pcm" or "audio/pcm16" or "audio/x-pcm") return data;
        if (data.Length < 12 || !data.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !data.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new ProviderRequestException("Rime transcription requires a 16 kHz mono PCM16 WAV file or headerless PCM16.", 422);
        var valid = false;
        for (var offset = 12; offset + 8 <= data.Length;)
        {
            var size = BitConverter.ToUInt32(data, offset + 4);
            var id = data.AsSpan(offset, 4);
            var body = offset + 8;
            if (id.SequenceEqual("fmt "u8) && body + 16 <= data.Length)
                valid = BitConverter.ToUInt16(data, body) == 1 && BitConverter.ToUInt16(data, body + 2) == 1
                    && BitConverter.ToUInt32(data, body + 4) == 16_000 && BitConverter.ToUInt16(data, body + 14) == 16;
            else if (id.SequenceEqual("data"u8))
            {
                if (!valid) break;
                var length = (int)Math.Min(size, (uint)(data.Length - body));
                return data.AsSpan(body, length).ToArray();
            }
            offset = (int)Math.Min(int.MaxValue, body + (long)size + (size & 1));
        }
        throw new ProviderRequestException("Rime transcription requires a 16 kHz mono PCM16 WAV file or headerless PCM16.", 422);
    }
}
