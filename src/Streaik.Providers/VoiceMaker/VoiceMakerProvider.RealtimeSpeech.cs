using System.Globalization;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class VoiceMakerProvider
{
    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechCoreAsync(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("VoiceMaker speech requires ordered text parts.");
        if (request.OutputFormat?.Rate is { } rate && rate != 24000)
            throw new ProviderRequestException("VoiceMaker live speech outputs 24 kHz PCM.", 422);
        var options = ReadScoped(Id, request.ProviderOptions, SpeechControls);
        if (request.Language is { Length: > 0 } language) NativeVideoMedia.Default(options, "language", language);
        var voice = request.Text[0].Voice ?? request.Voice;
        if (request.Text.Any(part => (part.Voice ?? request.Voice) != voice || part.ProviderOptions?.ContainsKey(Id) == true))
            throw new ProviderRequestException("VoiceMaker live speech uses one voice and configuration per session.", 422);
        return StreamSpeechCoreAsync(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)), Voice = voice,
            Speed = request.Speed, Instructions = request.Instructions, ResponseFormat = request.OutputFormat?.Type, AdditionalProperties = options },
            request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechCoreAsync(AudioSpeechRequest request, bool raw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 5000)
            throw new ProviderRequestException("VoiceMaker live speech requires the tts model and 1–5000 characters.", 422);
        var options = Read(Id, request.AdditionalProperties, SpeechControls);
        if (request.ResponseFormat is not (null or "pcm" or "pcm16" or "raw" or "audio/pcm") || request.Instructions is not null
            || options.Keys.Any(name => name is not ("voice_id" or "language" or "speed" or "quality")))
            throw new ProviderRequestException("VoiceMaker live speech supports PCM output and stream settings only.", 422);
        var voice = StringOption(options, "voice_id") ?? (string.IsNullOrWhiteSpace(request.Voice) ? "aisha" : request.Voice);
        var query = "voice_id=" + Uri.EscapeDataString(voice);
        foreach (var name in new[] { "language", "quality" })
            if (StringOption(options, name) is { } value) query += $"&{name}=" + Uri.EscapeDataString(value);
        if (options.TryGetValue("speed", out var speed))
        {
            if (speed.ValueKind != JsonValueKind.Number) throw new ProviderRequestException("VoiceMaker speed must be numeric.");
            query += "&speed=" + Uri.EscapeDataString(speed.GetRawText());
        }
        else if (request.Speed is { } pace) query += "&speed=" + pace.ToString(CultureInfo.InvariantCulture);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var token = limit.Token;
        var lease = await CreateRealtimeTokenAsync(Speech, new(), headers, token);
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol("vmk.v1");
        socket.Options.AddSubProtocol("vmk.key." + lease.Token);
        try { await socket.ConnectAsync(new Uri(lease.Url + "?" + query), token); }
        catch (WebSocketException) { throw new ProviderRequestException("Could not connect to VoiceMaker live speech.", 502); }
        var buffer = new byte[64 * 1024];
        using var frame = new MemoryStream();
        var ready = false;
        long bytes = 0;
        int? chunk = null;
        while (true)
        {
            var packet = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (packet.MessageType == WebSocketMessageType.Close || frame.Length + packet.Count > 1024 * 1024)
                throw new JsonException("VoiceMaker ended speech without a valid completion.");
            frame.Write(buffer, 0, packet.Count);
            if (!packet.EndOfMessage) continue;
            if (packet.MessageType == WebSocketMessageType.Binary)
            {
                bytes += frame.Length;
                if (chunk is null || frame.Length % 2 != 0 || bytes > 32 * 1024 * 1024) throw new JsonException("Invalid VoiceMaker audio frame.");
                if (frame.Length > 0) yield return new SpeechAudioPart { Audio = Convert.ToBase64String(frame.GetBuffer(), 0, (int)frame.Length),
                    AudioFormat = new() { Type = "audio/pcm", Rate = 24000 } };
            }
            else
            {
                using var doc = JsonDocument.Parse(frame.GetBuffer().AsMemory(0, (int)frame.Length));
                var part = doc.RootElement;
                var type = String(part, "type");
                var index = Property(part, "index") is { ValueKind: JsonValueKind.Number } i && i.TryGetInt32(out var n) ? n : (int?)null;
                switch (type)
                {
                    case "error": throw new ProviderRequestException("VoiceMaker rejected the live speech request.", 502);
                    case "session.begin":
                        if (ready || Number(part, "sample_rate") != 24000 || String(part, "encoding") != "pcm_s16le")
                            throw new JsonException("VoiceMaker returned incompatible speech settings.");
                        ready = true;
                        foreach (var text in SplitText(request.Input)) await Send(new { type = "Text", text });
                        await Send(new { type = "CloseStream" });
                        yield return new SpeechStreamStartPart { Warnings = [] };
                        break;
                    case "chunk.start" when ready && chunk is null && index is not null: chunk = index; break;
                    case "chunk.end" when chunk is not null && index == chunk: chunk = null; break;
                    case "chunk.start" or "chunk.end": throw new JsonException("Invalid VoiceMaker speech chunk.");
                    case "session.end":
                        if (!ready || bytes == 0 || chunk is not null || String(part, "reason") != "client_close")
                            throw new JsonException("VoiceMaker ended speech without a valid completion.");
                        if (raw) yield return new SpeechRawPart { RawValue = SafeResult(part, lease.Token) };
                        yield return new SpeechFinishPart { ProviderMetadata = Metadata(Id, SafeResult(part, lease.Token)) };
                        yield break;
                }
                if (raw) yield return new SpeechRawPart { RawValue = SafeResult(part, lease.Token) };
            }
            frame.SetLength(0);
        }

        ValueTask Send(object message) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(), WebSocketMessageType.Text, true, token);
    }

    private static IEnumerable<string> SplitText(string text)
    {
        for (var start = 0; start < text.Length;)
        {
            var end = Math.Min(start + 2000, text.Length);
            if (end < text.Length)
            {
                for (var i = end - 1; i > start; i--)
                    if (char.IsWhiteSpace(text[i])) { end = i + 1; break; }
                if (char.IsHighSurrogate(text[end - 1])) end--;
            }
            yield return text[start..end];
            start = end;
        }
    }
}
