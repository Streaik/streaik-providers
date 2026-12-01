using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SmallestAIProvider
{
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "voice", "response_format", "stream_format", "instructions" };
    private static readonly HashSet<string> TranscriptFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "audio", "file", "response_format", "stream", "timestamp_granularities", "timestamp_granularities[]" };
    private static readonly Dictionary<string, string> SpeechAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sampleRate"] = "sample_rate", ["outputFormat"] = "output_format", ["pronunciationDicts"] = "pronunciation_dicts",
        ["numberPronunciationLanguage"] = "number_pronunciation_language", ["sessionId"] = "session_id",
        ["requestId"] = "request_id", ["wordTimestamps"] = "word_timestamps"
    };
    private static readonly Dictionary<string, string> TranscriptAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wordTimestamps"] = "word_timestamps", ["genderDetection"] = "gender_detection", ["emotionDetection"] = "emotion_detection",
        ["redactPii"] = "redact_pii", ["redactPci"] = "redact_pci", ["webhookUrl"] = "webhook_url",
        ["webhookMethod"] = "webhook_method", ["webhookExtra"] = "webhook_extra"
    };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = SpeechPayload(request, SpeechOptions(request.AdditionalProperties));
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "waves/v1/tts") { Content = JsonContent.Create(plan.Body, options: Json) };
        outbound.Headers.Authorization = new("Bearer", ApiKey());
        outbound.Headers.Accept.ParseAdd("audio/wav");
        NativeHttp.ApplyHeaders(outbound, headers);
        var response = await NativeHttp.SendAsync(client, outbound, ct);
        response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(Mime(plan.Format, plan.Rate));
        return response;
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechCoreAsync(SpeechPayload(request, SpeechOptions(request.AdditionalProperties)), false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(x => x is null || x.Type != "text" || x.Text is null))
            throw new ProviderRequestException("SmallestAI speech requires ordered text parts.");
        var audio = new AudioSpeechRequest { Model = request.Model, Input = string.Concat(request.Text.Select(x => x.Text)),
            Speed = request.Speed, ResponseFormat = request.OutputFormat?.Type, Instructions = request.Instructions };
        SpeechPlan? plan = null;
        foreach (var part in request.Text)
        {
            var options = SpeechOptions(request.ProviderOptions, scoped: true);
            foreach (var (name, value) in SpeechOptions(part.ProviderOptions, scoped: true)) options[name] = value?.DeepClone();
            if (request.Language is { } language) options["language"] = language;
            if (request.OutputFormat?.Rate is { } rate)
            {
                if (rate is not (8000 or 16000 or 24000 or 44100)) throw new ProviderRequestException("Invalid SmallestAI sample rate.");
                options["sample_rate"] = (int)rate;
            }
            audio.Voice = part.Voice ?? request.Voice;
            var effective = SpeechPayload(audio, options);
            if (plan is not null && !JsonNode.DeepEquals(plan.Body, effective.Body))
                throw new ProviderRequestException("SmallestAI SSE speech requires one voice and synthesis configuration per request.", 422);
            plan ??= effective;
        }
        return StreamSpeechCoreAsync(plan!, request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechCoreAsync(SpeechPlan plan, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "waves/v1/tts/live") { Content = JsonContent.Create(plan.Body, options: Json) };
        outbound.Headers.Authorization = new("Bearer", ApiKey());
        outbound.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        yield return new SpeechStreamStartPart { Warnings = plan.Warnings };
        yield return new SpeechResponseMetadataPart { ModelId = $"{Id}/{plan.Model}", Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        await foreach (var part in NativeHttp.ReadSseAsync<JsonElement>(response, Json, Done, ct))
        {
            var status = Property(part, "status");
            if ((status.ValueKind is JsonValueKind.String or JsonValueKind.Number && status.ToString() is not ("200" or "206"))
                || Property(part, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False))
                throw new JsonException("SmallestAI returned an error in the speech stream.");
            if (includeRaw) yield return new SpeechRawPart { RawValue = part };
            var raw = ToObject(part);
            raw.Remove("audio");
            var metadata = NativeMediaOptions.Metadata(Id, raw);
            var terminal = Done(part);
            if (String(part, "audio") is { Length: > 0 } data)
            {
                try { _ = Convert.FromBase64String(data); }
                catch (FormatException ex) { throw new JsonException("SmallestAI returned invalid base64 audio.", ex); }
                yield return new SpeechAudioPart { Audio = data, AudioFormat = new() { Type = plan.Format == "pcm" ? "audio/pcm" : Mime(plan.Format, plan.Rate), Rate = plan.Rate },
                    ProviderMetadata = metadata };
            }
            else if (!terminal) throw new JsonException("SmallestAI returned a speech event without audio or completion.");
            if (terminal) { yield return new SpeechFinishPart { ProviderMetadata = metadata }; yield break; }
        }
        throw new JsonException("SmallestAI speech stream ended before completion.");

        static bool Done(JsonElement part) => Property(part, "done").ValueKind == JsonValueKind.True;
    }

    private static JsonObject SpeechOptions(IReadOnlyDictionary<string, JsonElement>? options, bool scoped = false)
    {
        var body = new JsonObject();
        foreach (var (name, value) in scoped ? NativeMediaOptions.ReadScoped(Id, options, SpeechFields) : NativeMediaOptions.Read(Id, options, SpeechFields))
            body[SpeechAliases.GetValueOrDefault(name, name)] = Copy(value);
        return body;
    }

    private sealed record SpeechPlan(JsonObject Body, string Model, string Format, int Rate, List<object> Warnings);

    private static SpeechPlan SpeechPayload(AudioSpeechRequest request, JsonObject body)
    {
        var pieces = request.Model.Split('/', 2);
        var model = NormalizeSpeechModel(pieces[0]);
        if (model is not (Lightning or LightningPro)) throw new ProviderRequestException("Unsupported SmallestAI speech model.", 422);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.Trim().Length > 8000)
            throw new ProviderRequestException("SmallestAI speech requires 1 to 8000 characters.");
        var voice = pieces.Length > 1 ? pieces[1].Trim() : request.Voice?.Trim() ?? Text(body["voice_id"]);
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("SmallestAI speech requires a voice or model/voice shortcut.");
        var rate = body["sample_rate"] is null ? 44100 : body["sample_rate"] is JsonValue sample && sample.TryGetValue<int>(out var sampleRate) ? sampleRate : 0;
        if (rate is not (8000 or 16000 or 24000 or 44100)) throw new ProviderRequestException("Invalid SmallestAI sample rate.");
        var speed = request.Speed ?? (body["speed"] is null ? 1d : body["speed"] is JsonValue value && value.TryGetValue<double>(out var rawSpeed) ? rawSpeed : 0);
        if (!double.IsFinite(speed) || speed is < 0.5 or > 2) throw new ProviderRequestException("SmallestAI speech speed must be between 0.5 and 2.");
        var format = (request.ResponseFormat ?? Text(body["output_format"]) ?? "wav").Trim().ToLowerInvariant() switch
        {
            "audio/pcm" or "audio/l16" or "pcm" => "pcm", "audio/mpeg" or "audio/mp3" or "mpeg" or "mp3" => "mp3",
            "audio/wav" or "audio/x-wav" or "wave" or "wav" => "wav", "audio/basic" or "audio/ulaw" or "ulaw" => "ulaw",
            "audio/alaw" or "alaw" => "alaw", _ => throw new ProviderRequestException("Unsupported SmallestAI speech output format.", 422)
        };
        body["text"] = request.Input; body["voice_id"] = voice; body["model"] = model;
        body["sample_rate"] = rate; body["speed"] = speed; body["output_format"] = format;
        var warnings = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
        if (pieces.Length > 1 && request.Voice is { Length: > 0 } other && !voice.Equals(other, StringComparison.OrdinalIgnoreCase))
            warnings.Add(new { type = "ignored", feature = "voice", reason = "Voice is derived from the model ID." });
        return new(body, request.Model, format, rate, warnings);
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static string Mime(string format, int rate) => format switch
    { "mp3" => "audio/mpeg", "pcm" => $"audio/L16;rate={rate}", "ulaw" or "alaw" => "audio/basic", _ => "audio/wav" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("SmallestAI batch transcription supports pulse and pulse-pro.", 422);
        model = model.ToLowerInvariant();
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in NativeMediaOptions.Read(Id, options, TranscriptFields))
        {
            if (value.ValueKind == JsonValueKind.Null) continue;
            fields[TranscriptAliases.GetValueOrDefault(name, name)] = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        }
        if (options is not null && (RequestsWordTimestamps(options.GetValueOrDefault("timestamp_granularities"))
            || RequestsWordTimestamps(options.GetValueOrDefault("timestamp_granularities[]"))))
            fields["word_timestamps"] = "true";
        var lang = !string.IsNullOrWhiteSpace(language) ? language : fields.GetValueOrDefault("language") ?? "en";
        if (model == PulsePro && !lang.Equals("en", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("SmallestAI pulse-pro supports English only.", 422);
        if (model != PulsePro && fields.Keys.Any(name => name is "webhook_url" or "webhook_method" or "webhook_extra"))
            throw new ProviderRequestException("SmallestAI webhooks require pulse-pro.", 422);
        if (fields.TryGetValue("webhook_method", out var method))
            fields["webhook_method"] = method.ToUpperInvariant() is "POST" or "GET" ? method.ToUpperInvariant()
                : throw new ProviderRequestException("SmallestAI webhook_method must be GET or POST.");
        fields["model"] = model;
        fields["language"] = lang;
        var query = string.Join("&", fields.Select(x => $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(x.Value)}"));
        using var client = CreateClient();
        using var content = new StreamContent(audio);
        content.Headers.ContentType = new("application/octet-stream");
        using var response = await SendAsync(client, HttpMethod.Post, "waves/v1/stt/?" + query, content, "Bearer", ApiKey(), headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var segments = Segments(Property(raw, "utterances"), "text").ToArray();
        return new() { Text = String(raw, "transcription") ?? "", Language = String(raw, "language") ?? lang,
            DurationInSeconds = Number(Property(raw, "metadata"), "duration"),
            Segments = segments.Length > 0 ? segments : Segments(Property(raw, "words"), "word").ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = $"{Id}/{model}", Body = raw, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    private static bool RequestsWordTimestamps(JsonElement timestamps) => timestamps.ValueKind == JsonValueKind.String
        ? timestamps.GetString()!.Split(',', StringSplitOptions.TrimEntries).Contains("word", StringComparer.OrdinalIgnoreCase)
        : Array(timestamps).Any(x => x.ValueKind == JsonValueKind.String && string.Equals(x.GetString(), "word", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<TranscriptionSegment> Segments(JsonElement values, string field)
    {
        foreach (var item in Array(values))
        {
            if (String(item, field) is not { Length: > 0 } text) continue;
            var start = Number(item, "start") ?? 0;
            yield return new() { Text = String(item, "speaker") is { Length: > 0 } speaker ? $"{speaker}: {text}" : text,
                StartSecond = start, EndSecond = Number(item, "end") ?? start };
        }
    }

    private static double? Number(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var result) ? result
            : double.TryParse(String(value, name), System.Globalization.CultureInfo.InvariantCulture, out result) && double.IsFinite(result) ? result : null;
}
