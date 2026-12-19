using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Zoom;

internal sealed partial class ZoomProvider : ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    private const int MaxAudioBytes = 100_000_000;
    private static readonly HashSet<string> AudioTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "audio/wav", "audio/x-wav", "audio/wave", "audio/mpeg", "audio/mp3", "audio/mp4", "audio/m4a", "audio/x-m4a",
        "audio/flac", "audio/x-flac", "audio/ogg", "audio/webm", "video/webm", "video/mp4", "video/quicktime"
    };
    private static readonly HashSet<string> ScribeControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "audio", "file", "stream", "response_format", "timestamp_granularities", "timestamp_granularities[]" };
    private static readonly HashSet<string> ScribeConfigControls = new(ScribeControls.Where(field => field != "model"), StringComparer.OrdinalIgnoreCase);
    private static readonly string[] ScribeFlags = ["timestamps", "word_time_offsets", "channel_separation", "diarization", "profanity_filter"];

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await ScribeAsync(model, audio, mediaType, language, Read(Id, options, ScribeControls, legacyMetadata: true), headers, ct)).Result;

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("Zoom Scribe requires an audio file.");
        if (file.Length == 0) throw new ProviderRequestException("Zoom Scribe requires a nonempty audio file.");
        if (file.Length > MaxAudioBytes) throw new ProviderRequestException("Zoom Scribe files must not exceed 100 MB.", 413);
        var format = request["response_format"].ToString().Trim().ToLowerInvariant();
        var streamField = request["stream"].ToString();
        var stream = false;
        if (streamField.Length != 0 && !bool.TryParse(streamField, out stream)) throw new ProviderRequestException("stream must be a boolean.");
        if (format is not ("" or "json" or "text" or "verbose_json"))
            throw new ProviderRequestException("Zoom Scribe supports json, text and verbose_json.", 422);
        var granularities = request["timestamp_granularities"].Concat(request["timestamp_granularities[]"]).ToArray();
        if (granularities.Any(item => item is not ("word" or "segment")) || granularities.Length > 0 && format != "verbose_json")
            throw new ProviderRequestException("Word and segment timestamp granularities require verbose_json.");

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in request)
        {
            if (ScribeControls.Contains(name)) continue;
            if (name is "prompt" or "temperature" or "chunking_strategy" or "include" or "include[]"
                or "known_speaker_names" or "known_speaker_names[]" or "known_speaker_references" or "known_speaker_references[]")
                throw new ProviderRequestException($"Zoom Scribe does not support '{name}'.", 422);
            if (name is Id or "providerOptions" or "providerMetadata" or "config" or "outputs" or "language_detection" or "vocabulary")
            {
                try { fields[name] = JsonSerializer.Deserialize<JsonElement>(value.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"Zoom Scribe '{name}' must be valid JSON."); }
            }
            else if (ScribeFlags.Contains(name, StringComparer.Ordinal))
                fields[name] = bool.TryParse(value, out var enabled) ? JsonSerializer.SerializeToElement(enabled)
                    : throw new ProviderRequestException($"Zoom Scribe '{name}' must be a boolean.");
            else fields[name] = JsonSerializer.SerializeToElement(value.ToString());
        }

        await using var audio = file.OpenReadStream();
        var (result, words, duration, body) = await ScribeAsync(model, audio, file.ContentType, request["language"],
            Read(Id, fields, ScribeControls, legacyMetadata: true), headers, ct, format, granularities.Contains("word"));
        var usage = new OpenAITranscriptionDurationUsage { Seconds = duration };
        if (stream)
        {
            var delta = result.Text.Length == 0 ? "" : Frame(new OpenAITranscriptionTextDelta { Delta = result.Text });
            return new(HttpStatusCode.OK) { Content = new StringContent(delta + Frame(new OpenAITranscriptionTextDone { Text = result.Text, Usage = usage }, body),
                Encoding.UTF8, "text/event-stream") };
        }
        if (format == "text") return new(HttpStatusCode.OK) { Content = new StringContent(result.Text, Encoding.UTF8, "text/plain") };
        object wire = format == "verbose_json" ? new OpenAITranscriptionVerboseResponse
        {
            Text = result.Text, Duration = duration, Language = result.Language ?? "", Words = words, Usage = usage,
            Segments = result.Segments?.Select((segment, i) => new OpenAITranscriptionSegment
            {
                Id = i, Seek = 0, Start = segment.StartSecond, End = segment.EndSecond, Text = segment.Text,
                Tokens = [], Temperature = 0, AverageLogprob = 0, CompressionRatio = 0, NoSpeechProbability = 0
            }).ToArray()
        } : new OpenAITranscriptionResponse { Text = result.Text, Usage = usage };
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(Wire(wire, body), options: Json) };
    }

    private async Task<(TranscriptionResponse Result, OpenAITranscriptionWord[] Words, double Duration, JsonElement Body)> ScribeAsync(
        string model, Stream audio, string mediaType, string? language, Dictionary<string, JsonElement> options,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct, string? format = null, bool wordGranularity = false)
    {
        if (model != "scribe" && !model.StartsWith("zoom-scribe-", StringComparison.Ordinal))
            throw new ProviderRequestException("Unsupported Zoom Scribe model.", 422);
        if (!MediaTypeHeaderValue.TryParse(mediaType, out var type) || type.MediaType is null || !AudioTypes.Contains(type.MediaType))
            throw new ProviderRequestException("Unsupported Zoom Scribe media type.", 415);
        var hasOutputs = options.Remove("outputs", out var outputs);
        var config = Config(options, ScribeConfigControls);
        config.TryAdd("timestamps", JsonSerializer.SerializeToElement(format is null or "verbose_json"));
        if (format is not null) config.TryAdd("word_time_offsets", JsonSerializer.SerializeToElement(wordGranularity));
        if (wordGranularity) Set(config, "word_time_offsets", true);
        if (!string.IsNullOrWhiteSpace(language) && !config.ContainsKey("language")) Set(config, "language", language);
        config.TryAdd("output_format", JsonSerializer.SerializeToElement("json"));
        if (OptionText(config, "output_format") != "json") throw new ProviderRequestException("Zoom Scribe returns JSON from the upstream API.", 422);
        if (model != "scribe")
        {
            if (config.TryGetValue("model", out var configured) && configured.ValueKind != JsonValueKind.Null && OptionText(config, "model") != model)
                throw new ProviderRequestException("Zoom config.model conflicts with the selected model.");
            Set(config, "model", model);
        }
        else if (config.TryGetValue("model", out var configured) && configured.ValueKind != JsonValueKind.Null) _ = OptionText(config, "model");
        ValidateScribeConfig(config);
        if (hasOutputs && (outputs.ValueKind != JsonValueKind.Object
            || Property(Property(outputs, "text_polishing"), "enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
            throw new ProviderRequestException("Zoom outputs.text_polishing.enabled must be a boolean.");

        if (audio.CanSeek && audio.Length - audio.Position is <= 0 or > MaxAudioBytes)
            throw new ProviderRequestException("Zoom Scribe requires a nonempty audio file of at most 100 MB.", audio.Length > MaxAudioBytes ? 413 : 400);
        var payload = new Dictionary<string, object> { ["file"] = await BoundedBase64Async(audio, MaxAudioBytes, ct), ["config"] = config };
        if (hasOutputs) payload["outputs"] = outputs;
        var timestamp = DateTime.UtcNow;
        var (body, upstream) = await SendAsync("scribe/transcribe", payload, headers, ct);
        _ = RequiredString(body, "request_id");
        var duration = Seconds(body, "duration_sec");
        if (duration > 7200) throw new JsonException("Zoom Scribe returned audio longer than two hours.");
        var result = Property(body, "result");
        var text = String(result, "text_display") ?? throw new JsonException("Zoom Scribe requires result.text_display.");
        var segments = new List<TranscriptionSegment>();
        var words = new List<OpenAITranscriptionWord>();
        foreach (var segment in OptionalArray(result, "segments"))
        {
            var start = Seconds(segment, "start");
            var end = Seconds(segment, "end");
            if (end < start) throw new JsonException("Invalid Zoom segment timestamps.");
            segments.Add(new() { Text = String(segment, "text") ?? throw new JsonException("Missing Zoom segment text."), StartSecond = (float)start, EndSecond = (float)end });
            foreach (var word in OptionalArray(segment, "words"))
            {
                var wordStart = Seconds(word, "start");
                var wordEnd = Seconds(word, "end");
                if (wordEnd < wordStart) throw new JsonException("Invalid Zoom word timestamps.");
                words.Add(new() { Word = String(word, "word") ?? throw new JsonException("Missing Zoom word."), Start = wordStart, End = wordEnd });
            }
        }
        return (new TranscriptionResponse
        {
            Text = text, Language = String(result, "language") ?? OptionText(config, "language"), DurationInSeconds = (float)duration, Segments = segments,
            ProviderMetadata = Metadata(Id, body), Response = new()
            {
                ModelId = $"{Id}/{String(body, "model") ?? model}", Timestamp = timestamp, Body = body,
                Headers = upstream.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase)
            }
        }, words.ToArray(), duration, body);
    }

    private static void ValidateScribeConfig(Dictionary<string, JsonElement> config)
    {
        _ = OptionText(config, "language");
        _ = OptionText(config, "vocabulary_id");
        foreach (var field in ScribeFlags)
            if (config.TryGetValue(field, out var flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ProviderRequestException($"Zoom Scribe {field} must be a boolean.");
        if (config.TryGetValue("language_detection", out var detection))
        {
            var languages = Property(detection, "candidate_languages");
            if (String(detection, "mode") is not ("once" or "continuous") || languages.ValueKind != JsonValueKind.Undefined
                && (languages.ValueKind != JsonValueKind.Array || languages.GetArrayLength() == 0
                    || languages.EnumerateArray().Any(lang => lang.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(lang.GetString()))))
                throw new ProviderRequestException("Zoom language_detection requires once or continuous and optional nonempty candidate_languages.");
        }
        if (config.TryGetValue("vocabulary", out var vocabulary))
        {
            var phrases = Property(vocabulary, "phrases");
            if (phrases.ValueKind != JsonValueKind.Array || phrases.GetArrayLength() > 100 || phrases.EnumerateArray().Any(phrase => phrase.ValueKind != JsonValueKind.String))
                throw new ProviderRequestException("Zoom vocabulary.phrases supports up to 100 strings.");
        }
    }

    private static IEnumerable<JsonElement> OptionalArray(JsonElement body, string name) => Property(body, name) switch
    {
        { ValueKind: JsonValueKind.Undefined } => [],
        { ValueKind: JsonValueKind.Array } array => array.EnumerateArray(),
        _ => throw new JsonException($"Invalid Zoom {name} array.")
    };

    private static double Seconds(JsonElement body, string name) => Property(body, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetDouble(out var number) && double.IsFinite(number) && number is >= 0 and <= float.MaxValue
        ? number : throw new JsonException($"Invalid Zoom '{name}' timestamp.");

    private static string Frame(object value, JsonElement? body = null) => $"data: {(body is { } raw ? Wire(value, raw).ToJsonString() : JsonSerializer.Serialize(value, Json))}\n\n";

    private static System.Text.Json.Nodes.JsonObject Wire(object value, JsonElement body)
    {
        var wire = ToObject(value);
        wire["providerMetadata"] = ToObject(Metadata(Id, body));
        return wire;
    }
}
