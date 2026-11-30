using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GradiumProvider
{
    private const string SpeechPath = "api/post/speech/tts";
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "type", "voice", "response_format", "stream_format", "stream", "only_audio", "instructions", "speed", "language" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireText(request.Input);
        var plan = SpeechPlan(request.Model, request.Voice, request.ResponseFormat, null,
            NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields), false);
        using var client = clients.CreateClient(Id);
        using var response = await PostAsync(client, SpeechPath, SpeechBody(plan, request.Input, onlyAudio: true), "audio/*", headers, ct);
        // Transfer ownership of the audio stream to the response returned to the gateway.
        var content = response.Content;
        var responseHeaders = SafeHeaders(response);
        if (content.Headers.ContentType?.MediaType is null or "application/octet-stream")
            content.Headers.ContentType = new(MimeType(plan.Format));
        response.Content = null;
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, new { audioFormat = plan.Format, headers = responseHeaders }));
    }

    public async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        RequireText(request.Input);
        var plan = SpeechPlan(request.Model, request.Voice, request.ResponseFormat, null,
            NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields), false);
        using var client = clients.CreateClient(Id);
        using var response = await PostAsync(client, SpeechPath, SpeechBody(plan, request.Input, onlyAudio: false), "application/x-ndjson", headers, ct);
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = SafeHeaders(response) };
        JsonElement? terminal = null;
        await foreach (var frame in ReadEventsAsync(response, ct))
        {
            switch (String(frame, "type"))
            {
                case "audio": if (ReadAudioPart(frame, plan) is { } audio) yield return audio; break;
                case "ready" or "text" or "flushed": yield return SpeechMetadata(request.Model, frame); break;
                case "end_of_stream": terminal = frame; break;
                case "error": throw SpeechError(frame);
                default: throw new JsonException("Gradium returned an unknown speech event.");
            }
            if (terminal is not null) break;
        }
        yield return new SpeechFinishPart { ProviderMetadata = terminal is { } done ? NativeMediaOptions.Metadata(Id, done) : null };
    }

    public async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 }) throw new ProviderRequestException("Gradium requires at least one speech text part.");
        var defaults = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechFields);
        SpeechConfig? plan = null;
        var text = new StringBuilder();
        foreach (var part in request.Text)
        {
            if (part?.Text is null || !string.Equals(part.Type, "text", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Gradium supports text parts only.");
            var options = new Dictionary<string, JsonElement>(defaults, StringComparer.Ordinal);
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechFields)) options[name] = value;
            var current = SpeechPlan(request.Model, part.Voice ?? request.Voice, request.OutputFormat?.Type, request.OutputFormat?.Rate, options, true);
            if (plan is not null && !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(plan.Payload, Json), JsonSerializer.SerializeToElement(current.Payload, Json)))
                throw new ProviderRequestException("Gradium requires one voice and configuration across speech parts.", 422);
            plan = current;
            text.Append(part.Text);
        }
        var input = text.ToString();
        RequireText(input);
        var config = plan!;
        var warnings = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
        if (!string.IsNullOrWhiteSpace(request.Language)) warnings.Add(new { type = "ignored", feature = "language", reason = "language is voice-dependent" });
        if (request.Speed is not null) warnings.Add(new { type = "unsupported", feature = "speed" });

        using var client = clients.CreateClient(Id);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("x-api-key", RequiredKey(credentials, Id));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var endpoint = new UriBuilder(new Uri(client.BaseAddress!, "api/speech/tts")) { Scheme = "wss" }.Uri;
        try { await socket.ConnectAsync(endpoint, client, token); }
        catch (WebSocketException) { throw new HttpRequestException("Could not open the Gradium speech stream."); }

        var buffer = new byte[16 * 1024];
        await SendAsync(socket, config.Payload, token);
        var ready = await ReadSocketEventAsync(socket, buffer, token);
        if (String(ready, "type") == "error") throw SpeechError(ready);
        if (String(ready, "type") != "ready") throw new JsonException("Expected a Gradium ready event.");
        yield return new SpeechStreamStartPart { Warnings = warnings };
        if (request.IncludeRawChunks == true) yield return new SpeechRawPart { RawValue = ready };
        yield return SpeechMetadata(request.Model, ready);
        await SendAsync(socket, new { type = "text", text = input }, token);
        await SendAsync(socket, new { type = "end_of_stream" }, token);

        var frames = new List<JsonElement> { ready };
        var hasAudio = false;
        while (true)
        {
            var frame = await ReadSocketEventAsync(socket, buffer, token);
            // The audio event itself is exposed with the chunk; do not buffer the entire audio a second time.
            var type = String(frame, "type");
            if (type != "audio") frames.Add(frame);
            if (request.IncludeRawChunks == true) yield return new SpeechRawPart { RawValue = frame };
            switch (type)
            {
                case "audio":
                    if (ReadAudioPart(frame, config) is { } audio) { hasAudio = true; yield return audio; }
                    break;
                case "ready" or "text" or "flushed": yield return SpeechMetadata(request.Model, frame); break;
                case "end_of_stream":
                    if (!hasAudio) throw new IOException("Gradium completed speech without audio.");
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, token);
                    yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, new { events = frames }) };
                    yield break;
                case "error": throw SpeechError(frame);
                default: throw new JsonException("Gradium returned an unknown speech event.");
            }
        }
    }

    private static SpeechConfig SpeechPlan(string model, string? voice, string? format, double? rate,
        Dictionary<string, JsonElement> options, bool socket)
    {
        var delimiter = model.IndexOf('/');
        var nativeModel = (delimiter < 0 ? model : model[..delimiter]).Trim();
        var nativeVoice = (delimiter < 0 ? voice ?? TakeString(options, "voice_id") : model[(delimiter + 1)..]).TrimOrNull();
        if (nativeModel.Length == 0 || nativeVoice is null) throw new ProviderRequestException("Gradium requires a model and a voice ID.");
        nativeModel = TakeString(options, "model_name").TrimOrNull() ?? nativeModel;
        var nativeFormat = (format ?? TakeString(options, "output_format")).TrimOrNull()?.ToLowerInvariant() ?? "wav";
        nativeFormat = nativeFormat switch
        {
            "wave" or "audio/wav" or "audio/x-wav" => "wav",
            "ogg" or "audio/ogg" or "audio/opus" => "opus",
            "pcm16" or "audio/pcm" or "audio/l16" => "pcm",
            "mulaw_8000" => "ulaw_8000",
            _ => nativeFormat
        };
        if (nativeFormat == "pcm" && rate is 8000 or 16000 or 22050 or 24000 or 44100 or 48000)
            nativeFormat = FormattableString.Invariant($"pcm_{rate}");
        int? sampleRate = nativeFormat switch
        {
            "wav" or "pcm" or "opus" or "pcm_48000" => 48000,
            "pcm_8000" or "ulaw_8000" or "alaw_8000" => 8000,
            "pcm_16000" => 16000, "pcm_22050" => 22050, "pcm_24000" => 24000, "pcm_44100" => 44100, _ => null
        };
        if (socket && sampleRate is null || rate is not null && rate != sampleRate)
            throw new ProviderRequestException("Gradium does not support this speech format and sample rate.");

        foreach (var name in options.Keys.Where(name => name.Equals("voice_id", StringComparison.OrdinalIgnoreCase)
            || name.Equals("model_name", StringComparison.OrdinalIgnoreCase) || name.Equals("output_format", StringComparison.OrdinalIgnoreCase)).ToArray())
            options.Remove(name);
        options["voice_id"] = JsonSerializer.SerializeToElement(nativeVoice);
        options["output_format"] = JsonSerializer.SerializeToElement(nativeFormat);
        if (socket || !nativeModel.Equals(DefaultModel, StringComparison.OrdinalIgnoreCase)) options["model_name"] = JsonSerializer.SerializeToElement(nativeModel);
        if (socket) options["type"] = JsonSerializer.SerializeToElement("setup");
        return new(options, nativeFormat, sampleRate);
    }

    private static string? TakeString(Dictionary<string, JsonElement> options, string field)
    {
        var name = options.Keys.FirstOrDefault(name => name.Equals(field, StringComparison.OrdinalIgnoreCase));
        if (name is null || options[name].ValueKind == JsonValueKind.Null) return null;
        return options[name].ValueKind == JsonValueKind.String ? options[name].GetString() : throw new ProviderRequestException($"Gradium {field} must be a string.");
    }

    private static HttpContent SpeechBody(SpeechConfig config, string text, bool onlyAudio)
        => JsonContent.Create(new Dictionary<string, JsonElement>(config.Payload)
        { ["text"] = JsonSerializer.SerializeToElement(text), ["only_audio"] = JsonSerializer.SerializeToElement(onlyAudio) }, options: Json);

    private static void RequireText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new ProviderRequestException("Gradium requires speech text.");
    }

    private static string MimeType(string format) => format switch
    {
        "wav" => "audio/wav", "opus" => "audio/ogg", "ulaw_8000" => "audio/basic", "alaw_8000" => "audio/alaw",
        "mp3" => "audio/mpeg", _ when format.StartsWith("pcm", StringComparison.Ordinal) => "audio/pcm", _ => "application/octet-stream"
    };

    private static SpeechAudioPart? ReadAudioPart(JsonElement frame, SpeechConfig config)
    {
        var encoded = String(frame, "audio") ?? throw new JsonException("Gradium speech event is missing audio.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException exception) { throw new JsonException("Gradium returned invalid base64 audio.", exception); }
        return bytes.Length == 0 ? null : new() { Audio = Convert.ToBase64String(bytes),
            AudioFormat = new() { Type = MimeType(config.Format), Rate = config.Rate }, ProviderMetadata = NativeMediaOptions.Metadata(Id, frame) };
    }

    private static SpeechResponseMetadataPart SpeechMetadata(string model, JsonElement frame)
        => new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = frame };

    private static IOException SpeechError(JsonElement frame)
        => new("Gradium speech stream failed: " + (String(frame, "message") ?? String(frame, "error") ?? "unknown error"));

    private static ValueTask SendAsync<T>(WebSocket socket, T message, CancellationToken ct)
        => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, Json).AsMemory(), WebSocketMessageType.Text, true, ct);

    private static async Task<JsonElement> ReadSocketEventAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        using var message = new MemoryStream();
        while (true)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > 8 * 1024 * 1024)
                throw new IOException("Gradium sent an invalid or incomplete speech event.");
            message.Write(buffer, 0, frame.Count);
            if (!frame.EndOfMessage) continue;
            using var document = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
            return document.RootElement.Clone();
        }
    }

    private sealed record SpeechConfig(Dictionary<string, JsonElement> Payload, string Format, int? Rate);
}

file static class GradiumSpeechStrings
{
    public static string? TrimOrNull(this string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
