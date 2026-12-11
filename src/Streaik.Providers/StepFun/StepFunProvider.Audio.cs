using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class StepFunProvider
{
    private static readonly HashSet<string> AudioReserved = new(StringComparer.OrdinalIgnoreCase)
    { "model", "input", "stream", "stream_format", "file", "authorization", "api-key", "api_key", "apiKey", "x-api-key", "headers" };

    private static Dictionary<string, JsonElement> AudioOptions(IReadOnlyDictionary<string, JsonElement>? options)
        => NativeMediaOptions.Read(Id, options, AudioReserved);

    private static (Dictionary<string, JsonElement> Body, string Model, string Voice, string Format) SpeechBody(AudioSpeechRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("StepFun speech requires input.");
        var body = AudioOptions(request.AdditionalProperties);
        var parts = request.Model.Split('/', 2);
        var voice = (parts.Length == 2 ? parts[1] : request.Voice ?? StringOption(body, "voice"))?.Trim();
        if (string.IsNullOrEmpty(voice)) throw new ProviderRequestException("StepFun speech requires a voice.");
        var format = SpeechFormat(request.ResponseFormat ?? StringOption(body, "response_format"));
        NativeMediaOptions.Set(body, "model", parts[0]);
        NativeMediaOptions.Set(body, "voice", voice);
        NativeMediaOptions.Set(body, "input", request.Input);
        NativeMediaOptions.Set(body, "response_format", format);
        if (request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", Math.Clamp(speed, .5f, 2f));
        else if (body.TryGetValue("speed", out var rawSpeed) && rawSpeed.ValueKind == JsonValueKind.Number && rawSpeed.TryGetDouble(out var value))
            NativeMediaOptions.Set(body, "speed", Math.Clamp(value, .5, 2));
        if (body.TryGetValue("volume", out var volume) && volume.ValueKind != JsonValueKind.Null
            && (volume.ValueKind != JsonValueKind.Number || !volume.TryGetDouble(out var level) || level is < .1 or > 2))
            throw new ProviderRequestException("StepFun speech volume must be between 0.1 and 2.0.");
        if (body.TryGetValue("sample_rate", out var sampleRate) && sampleRate.ValueKind != JsonValueKind.Null
            && (sampleRate.ValueKind != JsonValueKind.Number || !sampleRate.TryGetDouble(out var rate)
                || rate is not (8000 or 16000 or 22050 or 24000 or 48000)))
            throw new ProviderRequestException("Unsupported StepFun speech sample rate.");
        var language = StringOption(body, "language");
        body.Remove("language");
        if (body.TryGetValue("voice_label", out var label) && label.ValueKind != JsonValueKind.Null)
        {
            if (label.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("StepFun voice_label must be an object.");
            var fields = label.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
            var selected = StringOption(fields, "language") ?? language;
            if (!string.IsNullOrWhiteSpace(selected))
            {
                fields.Remove("emotion"); fields.Remove("style");
                NativeMediaOptions.Set(fields, "language", selected);
            }
            else if (!string.IsNullOrWhiteSpace(StringOption(fields, "emotion"))) fields.Remove("style");
            NativeMediaOptions.Set(body, "voice_label", fields);
        }
        else if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(body, "voice_label", new { language });
        return (body, parts[0], voice, format);
    }

    private static string? StringOption(IReadOnlyDictionary<string, JsonElement> options, string name)
        => options.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string SpeechFormat(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        null or "" or "audio/mpeg" or "audio/mp3" => "mp3",
        "audio/ogg" => "opus",
        "audio/l16" or "pcm16" => "pcm",
        { } value when value.StartsWith("audio/", StringComparison.Ordinal) => value[6..],
        { } value => value
    };

    private static string SpeechMime(string format) => format switch { "mp3" => "audio/mpeg", "pcm" => "audio/pcm", _ => "audio/" + format };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (body, _, _, format) = SpeechBody(request);
        var key = ApiKey();
        using var client = CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, "audio/speech") { Content = JsonContent.Create(body) };
        message.Headers.Authorization = new("Bearer", key);
        NativeHttp.ApplyHeaders(message, headers);
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        upstream.Content.Headers.ContentType ??= new(SpeechMime(format));
        var result = new SpeechProviderResponse(upstream.Content, NativeMediaOptions.Metadata(Id,
            NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(new { headers = NativeHttp.SafeResponseMetadataHeaders(upstream) }), key)));
        upstream.Content = null;
        return result;
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEvents(request, headers, false, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("StepFun speech requires text parts.");
        var defaults = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, AudioReserved);
        AudioSpeechRequest ConvertPart(StreamingSpeechTextPart part)
        {
            var options = new Dictionary<string, JsonElement>(defaults, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, AudioReserved)) options[name] = value;
            if (request.Language is { } language) NativeMediaOptions.Set(options, "language", language);
            if (request.OutputFormat?.Rate is { } rate) NativeMediaOptions.Set(options, "sample_rate", rate);
            return new() { Model = request.Model, Input = part.Text, Voice = part.Voice ?? request.Voice, Speed = request.Speed,
                Instructions = request.Instructions, ResponseFormat = request.OutputFormat?.Type, AdditionalProperties = options };
        }
        var first = ConvertPart(request.Text[0]);
        foreach (var part in request.Text.Skip(1))
        {
            var next = ConvertPart(part);
            if (next.Voice != first.Voice || !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(first.AdditionalProperties),
                JsonSerializer.SerializeToElement(next.AdditionalProperties)))
                throw new ProviderRequestException("StepFun speech requires the same voice and options for each text part.");
        }
        first.Input = string.Concat(request.Text.Select(part => part.Text));
        return SpeechEvents(first, headers, request.IncludeRawChunks == true, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEvents(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        bool includeRaw, [EnumeratorCancellation] CancellationToken ct)
    {
        var (body, model, voice, format) = SpeechBody(request);
        model = model.ToLowerInvariant();
        if (model is not ("step-tts-2" or "stepaudio-2.5-tts") || format is not ("mp3" or "opus" or "flac" or "wav" or "pcm"))
        {
            using var response = await SpeakAsync(request, headers, ct);
            yield return new SpeechStreamStartPart();
            await using var audio = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[16384];
            while (await audio.ReadAsync(buffer, ct) is > 0 and var count)
                yield return new SpeechAudioPart { Audio = Convert.ToBase64String(buffer, 0, count),
                    AudioFormat = new() { Type = response.Content.Headers.ContentType?.MediaType ?? SpeechMime(format) } };
            yield return new SpeechFinishPart { ProviderMetadata = (response as SpeechProviderResponse)?.ProviderMetadata };
            yield break;
        }

        var key = ApiKey();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        ct = timeout.Token;
        using var connection = CreateClient(SpeechClient);
        var uri = new UriBuilder(new Uri(connection.BaseAddress!, "realtime/audio")) { Query = "model=" + Uri.EscapeDataString(model) };
        uri.Scheme = uri.Scheme == "http" ? "ws" : "wss";
        await socket.ConnectAsync(uri.Uri, connection, ct);
        var connected = await ReadSocketEvent(socket, ct);
        var session = String(Property(connected, "data"), "session_id");
        if (String(connected, "type") != "tts.connection.done" || string.IsNullOrEmpty(session)) throw new JsonException("Invalid StepFun speech handshake.");
        body.Remove("model"); body.Remove("input"); body.Remove("voice");
        if (body.Remove("speed", out var speed)) body.TryAdd("speed_ratio", speed);
        body.TryAdd("mode", JsonSerializer.SerializeToElement("sentence"));
        NativeMediaOptions.Set(body, "session_id", session);
        NativeMediaOptions.Set(body, "voice_id", voice);
        await SendSocketEvent(socket, "tts.create", body, ct);
        var created = await ReadSocketEvent(socket, ct);
        if (String(created, "type") != "tts.response.created" || String(Property(created, "data"), "session_id") != session)
            throw new JsonException("StepFun did not create the speech session.");
        await SendSocketEvent(socket, "tts.text.delta", new { session_id = session, text = request.Input }, ct);
        await SendSocketEvent(socket, "tts.text.done", new { session_id = session }, ct);
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow, Body = NativeMediaOptions.SafeResult(created, key) };
        while (true)
        {
            var frame = await ReadSocketEvent(socket, ct);
            var data = Property(frame, "data");
            var kind = String(frame, "type");
            if (String(data, "session_id") is { } eventSession && eventSession != session)
                throw new JsonException("Unexpected StepFun speech session.");
            var raw = NativeMediaOptions.SafeResult(frame, key);
            if (includeRaw) yield return new SpeechRawPart { RawValue = raw };
            if (kind == "tts.response.audio.delta" && String(data, "audio") is { Length: > 0 } audio)
            {
                if (audio.StartsWith("data:", StringComparison.Ordinal) && audio.IndexOf(',') is > 0 and var comma) audio = audio[(comma + 1)..];
                try { audio = Convert.ToBase64String(Convert.FromBase64String(audio)); }
                catch (FormatException error) { throw new IOException("StepFun returned invalid Base64 speech audio.", error); }
                yield return new SpeechAudioPart { Audio = audio, AudioFormat = new() { Type = SpeechMime(format) }, ProviderMetadata = NativeMediaOptions.Metadata(Id, raw) };
            }
            else if (kind == "tts.response.audio.done")
            {
                yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, raw) };
                yield break;
            }
        }
    }

    private static Task SendSocketEvent(ClientWebSocket socket, string type, object data, CancellationToken ct)
        => socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(new { type, data })), WebSocketMessageType.Text, true, ct);

    private static async Task<JsonElement> ReadSocketEvent(ClientWebSocket socket, CancellationToken ct)
    {
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > 8 * 1024 * 1024)
                throw new IOException("Invalid StepFun speech WebSocket frame.");
            message.Write(buffer, 0, frame.Count);
            if (!frame.EndOfMessage) continue;
            var value = JsonSerializer.Deserialize<JsonElement>(message.GetBuffer().AsSpan(0, (int)message.Length));
            if (String(value, "type") == "tts.response.error") throw new HttpRequestException("StepFun speech streaming failed.");
            return value;
        }
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        await audio.CopyToAsync(bytes, ct);
        var normalized = AudioOptions(options);
        await foreach (var part in TranscriptionEvents(model, Convert.ToBase64String(bytes.GetBuffer(), 0, (int)bytes.Length), mediaType,
            null, language, normalized, headers, false, ct))
            if (part is TranscriptionFinishPart done)
                return new() { Text = done.Text, Language = done.Language, ProviderMetadata = done.ProviderMetadata,
                    Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Body = done.ProviderMetadata?.GetValueOrDefault(Id) } };
        throw new IOException("StepFun did not finish transcription.");
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => TranscriptionEvents(request.Model, request.Audio, request.InputAudioFormat.Type, request.InputAudioFormat.Rate, null,
            NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, AudioReserved), headers, request.IncludeRawChunks == true, ct);

    internal IAsyncEnumerable<StreamingTranscriptionPart> StreamUploadAsync(string model, string audio, string mediaType, string? language,
        IReadOnlyDictionary<string, JsonElement> options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => TranscriptionEvents(model, audio, mediaType, null, language, AudioOptions(options), headers, false, ct);

    private async IAsyncEnumerable<StreamingTranscriptionPart> TranscriptionEvents(string model, string base64, string mediaType, double? rate,
        string? language, Dictionary<string, JsonElement> options, IReadOnlyDictionary<string, string> headers, bool includeRaw,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (base64.StartsWith("data:", StringComparison.Ordinal) && base64.IndexOf(',') is > 0 and var comma) base64 = base64[(comma + 1)..];
        if (base64.Length == 0) throw new ProviderRequestException("StepFun transcription requires audio.");
        var body = JsonSerializer.SerializeToNode(options)!.AsObject();
        var audio = Object(body, "audio");
        var input = Object(audio, "input");
        var config = Object(input, "transcription");
        var format = Object(input, "format");
        config["model"] = model;
        if (options.TryGetValue("enable_itn", out var itn)) config["enable_itn"] = JsonNode.Parse(itn.GetRawText());
        if (!string.IsNullOrWhiteSpace(language ??= StringOption(options, "language"))) config["language"] = language;
        if (format["type"] is null) format["type"] = AsrFormat(mediaType);
        if (rate is not null && format["rate"] is null) format["rate"] = rate.Value;
        audio["data"] = base64;
        var key = ApiKey();
        using var client = CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, "audio/asr/sse") { Content = JsonContent.Create(body) };
        message.Headers.Authorization = new("Bearer", key);
        message.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Expected a StepFun transcription event stream.");
        yield return new TranscriptionStreamStartPart();
        yield return new TranscriptionResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response).Where(pair => !pair.Value.Contains(key, StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase) };
        var transcript = new System.Text.StringBuilder();
        await foreach (var frame in NativeHttp.ReadSseAsync<JsonElement>(response, Json, frame => String(frame, "type") == "transcript.text.done", ct))
        {
            var safe = NativeMediaOptions.SafeResult(frame, key);
            var metadata = NativeMediaOptions.Metadata(Id, safe);
            if (includeRaw) yield return new TranscriptionRawPart { RawValue = safe };
            switch (String(frame, "type"))
            {
                case "error" or "transcript.error": throw new HttpRequestException("StepFun transcription stream failed.");
                case "transcript.text.delta" when String(safe, "delta") is { } delta:
                    transcript.Append(delta);
                    yield return new TranscriptionDeltaPart { Delta = delta, ProviderMetadata = metadata };
                    break;
                case "transcript.text.done":
                    yield return new TranscriptionFinishPart { Text = String(safe, "text") ?? transcript.ToString(),
                        Language = String(safe, "language") ?? (config["language"] as JsonValue)?.ToString(), ProviderMetadata = metadata };
                    yield break;
            }
        }
        // Some StepFun streams terminate with [DONE] instead of a separate final transcript.
        if (transcript.Length > 0)
        {
            yield return new TranscriptionFinishPart { Text = transcript.ToString(), Language = (config["language"] as JsonValue)?.ToString() };
            yield break;
        }
        throw new IOException("StepFun did not finish transcription.");
    }

    private static JsonObject Object(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject value) return value;
        if (parent[name] is not null) throw new ProviderRequestException($"StepFun '{name}' must be an object.");
        var created = new JsonObject();
        parent[name] = created;
        return created;
    }

    private static string AsrFormat(string mediaType) => mediaType.Split(';', 2)[0].Trim().ToLowerInvariant() switch
    {
        "audio/ogg" or "application/ogg" or "ogg" => "ogg",
        "audio/mpeg" or "audio/mp3" or "mp3" => "mp3",
        "audio/wav" or "audio/wave" or "audio/x-wav" or "wav" => "wav",
        "audio/mp4" or "audio/m4a" or "audio/x-m4a" or "m4a" => "m4a",
        "audio/pcm" or "audio/l16" or "application/octet-stream" or "pcm" => "pcm",
        _ => throw new ProviderRequestException("Unsupported StepFun transcription audio format.", 422)
    };
}
