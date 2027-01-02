using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SpeechifyProvider : ITranscriptionProvider, IStreamingTranscriptionProvider
{
    internal const string DictationModel = "homer-1.0";
    // One dictation accepts at most 5 minutes of audio, sent in frames of at most 256 KiB.
    private const int DictationAudioLimit = 5 * 60 * 32_000, DictationFrame = 64 * 1024;
    private static readonly Uri DictationUrl = new("wss://api.speechify.ai/v1/audio/dictation/ws");
    private static readonly HashSet<string> DictationReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "input_format" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await audio.CopyToAsync(buffer, ct);
        var pcm = ToPcm(buffer.ToArray(), mediaType);
        var native = NativeMediaOptions.ReadScoped(Id, options, DictationReserved);
        var text = "";
        JsonElement done = default;
        JsonElement? started = null;
        await foreach (var part in StreamDictationAsync(model, pcm, native, false, ct))
            switch (part)
            {
                case TranscriptionResponseMetadataPart { Body: JsonElement body }:
                    started = body;
                    break;
                case TranscriptionErrorPart { Error: { } error }: throw new ProviderRequestException($"Speechify dictation failed: {error}", 502);
                case TranscriptionFinishPart finish:
                    text = finish.Text;
                    done = finish.ProviderMetadata![Id];
                    break;
            }
        var billed = Property(done, "audio_duration_ms");
        return new()
        {
            Text = text,
            DurationInSeconds = billed.ValueKind == JsonValueKind.Number && billed.TryGetDouble(out var ms) ? ms / 1000d : pcm.Length / 32000d,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, new { started, done })
        };
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.InputAudioFormat is not { Rate: 16_000, Type: "pcm" or "pcm16" or "audio/pcm" or "audio/pcm16" or "audio/L16" })
            throw new ProviderRequestException("Speechify dictation requires headerless 16 kHz mono signed PCM16 little-endian.", 422);
        byte[] audio;
        try { audio = Convert.FromBase64String(request.Audio); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        return StreamDictationAsync(request.Model, audio, NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, DictationReserved),
            request.IncludeRawChunks == true, ct);
    }

    private async IAsyncEnumerable<StreamingTranscriptionPart> StreamDictationAsync(string model, byte[] audio,
        Dictionary<string, JsonElement> options, bool raw, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Speechify dictation uses model homer-1.0.", 422);
        if (audio.Length == 0 || audio.Length % 2 != 0) throw new ProviderRequestException("Speechify requires complete, non-empty PCM16 samples.");
        if (audio.Length > DictationAudioLimit) throw new ProviderRequestException("Speechify dictation accepts at most 5 minutes of audio.", 413);

        JsonElement? context = null;
        var query = new List<string> { "input_format=pcm_16000", "model=" + Uri.EscapeDataString(model) };
        foreach (var (name, value) in options)
        {
            if (name == "context") context = value;
            else if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                query.Add($"{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText())}");
            else throw new ProviderRequestException($"Speechify dictation option '{name}' must be a scalar value.", 422);
        }

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(360));
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        socket.Options.CollectHttpResponseDetails = true;
        try { await socket.ConnectAsync(new Uri($"{DictationUrl}?{string.Join('&', query)}"), client, lifetime.Token); }
        catch (WebSocketException) when ((int)socket.HttpStatusCode is >= 400 and < 600)
        { throw new ProviderRequestException("Speechify rejected the dictation WebSocket upgrade.", (int)socket.HttpStatusCode); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lifetime.IsCancellationRequested)
        { throw new ProviderRequestException("Speechify dictation WebSocket timed out.", 504); }

        var upload = SendDictationAsync(socket, context, audio, lifetime);
        try
        {
            yield return new TranscriptionStreamStartPart();
            while (true)
            {
                var message = await ReceiveDictationAsync(socket, ct, lifetime);
                var safe = NativeMediaOptions.SafeResult(message, key);
                if (raw) yield return new TranscriptionRawPart { RawValue = safe };
                switch (String(message, "type"))
                {
                    case "dictation.started":
                        yield return new TranscriptionResponseMetadataPart { ModelId = String(message, "model") ?? model, Timestamp = DateTime.UtcNow, Body = safe };
                        break;
                    case "dictation.partial":
                        yield return new TranscriptionPartialPart { Text = String(message, "text") ?? "", ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                        break;
                    case "dictation.done":
                        await upload;
                        yield return new TranscriptionFinishPart { Text = String(message, "text") ?? "", ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                        yield break;
                    case "dictation.error":
                        yield return new TranscriptionErrorPart { Error = safe };
                        yield break;
                }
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

    private static async Task SendDictationAsync(ClientWebSocket socket, JsonElement? context, byte[] audio, CancellationTokenSource lifetime)
    {
        try
        {
            if (context is { } value)
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "input.context", context = value }, Json),
                    WebSocketMessageType.Text, true, lifetime.Token);
            for (var offset = 0; offset < audio.Length; offset += DictationFrame)
                await socket.SendAsync(audio.AsMemory(offset, Math.Min(DictationFrame, audio.Length - offset)), WebSocketMessageType.Binary, true, lifetime.Token);
            await socket.SendAsync("{\"type\":\"input.close\"}"u8.ToArray(), WebSocketMessageType.Text, true, lifetime.Token);
        }
        catch { await lifetime.CancelAsync(); throw; }
    }

    private static async Task<JsonElement> ReceiveDictationAsync(ClientWebSocket socket, CancellationToken ct, CancellationTokenSource lifetime)
    {
        var chunk = new byte[4096];
        using var body = new MemoryStream();
        try
        {
            while (true)
            {
                var read = await socket.ReceiveAsync(chunk.AsMemory(), lifetime.Token);
                if (read.MessageType == WebSocketMessageType.Close) throw new IOException("Speechify closed the dictation without a terminal message.");
                if (read.MessageType != WebSocketMessageType.Text || body.Length + read.Count > 2 * 1024 * 1024)
                    throw new IOException("Unexpected Speechify dictation message.");
                body.Write(chunk, 0, read.Count);
                if (read.EndOfMessage) return JsonSerializer.Deserialize<JsonElement>(body.GetBuffer().AsSpan(0, (int)body.Length));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lifetime.IsCancellationRequested)
        { throw new ProviderRequestException("Speechify dictation timed out.", 504); }
    }

    // The dictation WebSocket is used with headerless 16 kHz mono PCM16.
    private static byte[] ToPcm(byte[] data, string mediaType)
    {
        var type = mediaType.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (type is "audio/l16" or "audio/pcm" or "audio/pcm16" or "audio/x-pcm") return data;
        if (data.Length < 12 || !data.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !data.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new ProviderRequestException("Speechify dictation requires a 16 kHz mono PCM16 WAV file or headerless PCM16.", 422);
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
        throw new ProviderRequestException("Speechify dictation requires a 16 kHz mono PCM16 WAV file or headerless PCM16.", 422);
    }
}
