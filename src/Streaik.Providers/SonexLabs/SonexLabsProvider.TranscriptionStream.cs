using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SonexLabsProvider
{
    private const int BytesPerSecond = 16_000 * 2;
    private static readonly byte[] EndAudio = "{\"type\":\"end\"}"u8.ToArray();

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!IsTranscriptionModel(request.Model)) throw new ProviderRequestException("Sonex Labs transcription uses Valmiki.", 422);
        if (request.InputAudioFormat is not { Rate: 16_000, Type: "pcm" or "pcm16" or "audio/pcm" or "audio/pcm16" })
            throw new ProviderRequestException("Valmiki streaming requires 16 kHz mono signed PCM16 little-endian. Use batch transcription for audio files.", 422);
        byte[] audio;
        try { audio = Convert.FromBase64String(request.Audio); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        if (audio.Length > 600 * BytesPerSecond) throw new ProviderRequestException("Valmiki streaming sessions are limited to ten minutes.", 413);
        if (audio.Length == 0 || audio.Length % 2 != 0) throw new ProviderRequestException("Expected complete PCM16 samples.");

        var key = ApiKey();
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connect.CancelAfter(TimeSpan.FromSeconds(15));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(15));
        using var client = CreateClient();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        socket.Options.CollectHttpResponseDetails = true;
        var url = new UriBuilder(client.BaseAddress!) { Scheme = "wss", Path = "/v1/transcribe/stream", Query = "" };
        try { await socket.ConnectAsync(url.Uri, client, connect.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && connect.IsCancellationRequested)
        { throw new ProviderRequestException("Valmiki did not open the WebSocket in time.", 504); }
        catch (WebSocketException) when ((int)socket.HttpStatusCode is >= 400 and < 600)
        { throw new ProviderRequestException("Valmiki rejected the WebSocket upgrade.", (int)socket.HttpStatusCode); }

        Task? sending = null;
        var utterances = new List<string>();
        try
        {
            while (true)
            {
                var part = await ReadTranscriptionEventAsync(socket, lifetime.Token);
                var safe = NativeMediaOptions.SafeResult(part, key);
                var type = String(part, "type");
                if (type == "ready")
                {
                    if (sending is not null) throw new IOException("Valmiki sent more than one ready event.");
                    sending = SendTranscriptionAudioAsync(socket, audio, lifetime);
                    yield return new TranscriptionStreamStartPart();
                    yield return new TranscriptionResponseMetadataPart { ModelId = String(safe, "model"), Timestamp = DateTime.UtcNow, Body = safe };
                }
                if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = safe };
                switch (type)
                {
                    case "error":
                        yield return new TranscriptionErrorPart { Error = safe };
                        yield break;
                    case "partial" when sending is not null:
                        yield return new TranscriptionPartialPart { Text = String(safe, "text") ?? throw new JsonException("Missing Valmiki partial text."),
                            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                        break;
                    case "final" when sending is not null:
                        var text = String(safe, "text") ?? throw new JsonException("Missing Valmiki final text.");
                        if (text.Length != 0) utterances.Add(text);
                        yield return new TranscriptionFinalPart { Text = text, ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                        break;
                    case "done":
                        if (sending is null) throw new IOException("Valmiki ended the stream before it was ready.");
                        await sending;
                        yield return new TranscriptionFinishPart { Text = string.Join(' ', utterances), ProviderMetadata = NativeMediaOptions.Metadata(Id, safe) };
                        yield break;
                }
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            if (sending is not null)
                try { await sending; }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException) { }
        }
    }

    private static async Task SendTranscriptionAudioAsync(ClientWebSocket socket, byte[] audio, CancellationTokenSource lifetime)
    {
        const int frameSize = BytesPerSecond / 10;
        try
        {
            for (var offset = 0; offset < audio.Length; offset += frameSize)
            {
                var size = Math.Min(frameSize, audio.Length - offset);
                await socket.SendAsync(audio.AsMemory(offset, size), WebSocketMessageType.Binary, true, lifetime.Token);
                await Task.Delay(TimeSpan.FromSeconds((double)size / BytesPerSecond), lifetime.Token);
            }
            await socket.SendAsync(EndAudio.AsMemory(), WebSocketMessageType.Text, true, lifetime.Token);
        }
        catch { await lifetime.CancelAsync(); throw; }
    }

    private static async Task<JsonElement> ReadTranscriptionEventAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var chunk = new byte[4096];
        using var body = new MemoryStream();
        while (true)
        {
            var read = await socket.ReceiveAsync(chunk.AsMemory(), ct);
            if (read.MessageType == WebSocketMessageType.Close)
                throw (int?)socket.CloseStatus switch
                {
                    4401 => new ProviderRequestException("Valmiki rejected the API key.", 401),
                    4402 => new ProviderRequestException("Valmiki reported insufficient balance.", 402),
                    4408 => new ProviderRequestException("Valmiki reached the ten-minute session limit.", 413),
                    4409 => new ProviderRequestException("Valmiki closed the session after thirty seconds without recognized speech.", 422),
                    _ => new IOException("Valmiki closed the stream without a done event.")
                };
            if (read.MessageType != WebSocketMessageType.Text || body.Length + read.Count > 1024 * 1024)
                throw new IOException("Unexpected Valmiki stream message.");
            body.Write(chunk, 0, read.Count);
            if (read.EndOfMessage) return JsonSerializer.Deserialize<JsonElement>(body.GetBuffer().AsSpan(0, (int)body.Length));
        }
    }
}
