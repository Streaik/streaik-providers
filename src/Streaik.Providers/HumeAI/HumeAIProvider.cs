using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HumeAIProviderRegistration
{
    public static IServiceCollection AddHumeAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "humeai", "https://api.hume.ai/");
        return services.AddProvider<HumeAIProvider>("humeai");
    }
}

internal sealed partial class HumeAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IStreamingSpeechEventsProvider, IChatAudioRoutingProvider, IDecisionsProvider
{
    private const string Id = "humeai";
    private const string Octave = "octave";
    private const string AudioDecisions = "audio-decisions";
    private const int MaxAudio = 25 * 1024 * 1024;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "instructions", "speed", "response_format", "stream", "stream_format", "utterances", "X-Hume-Api-Key" };

    public bool IsSpeechModel(string model) => model.Equals(Octave, StringComparison.OrdinalIgnoreCase)
        || model.StartsWith(Octave + "/", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        yield return new Model { Id = Octave, Type = "speech", OwnedBy = "HumeAI", Name = "HumeAI Octave 2" };
        yield return new Model { Id = AudioDecisions, Type = "decision", OwnedBy = "HumeAI", Name = "HumeAI Audio Decisions" };
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in new[] { "HUME_AI", "CUSTOM_VOICE" })
        {
            for (var page = 0; page < 1000; page++)
            {
                var root = await NativeHttp.GetAsync<JsonElement>(client, $"v0/tts/voices?provider={provider}&page_number={page}&page_size=100",
                    Auth(key), ct);
                var voices = root.ValueKind == JsonValueKind.Array ? root : new[] { "voices_page", "voices", "data", "items" }
                    .Select(name => Property(root, name)).FirstOrDefault(value => value.ValueKind == JsonValueKind.Array);
                foreach (var voice in Array(voices))
                {
                    var voiceId = String(voice, "id");
                    if (string.IsNullOrWhiteSpace(voiceId) || voiceId.Contains('/')) continue;
                    var source = VoiceProvider(String(voice, "provider")) ?? provider;
                    if (source.Contains('/')) continue;
                    var model = $"{Octave}/{source}/{voiceId}";
                    if (seen.Add(model)) yield return new Model { Id = model, Type = "speech", OwnedBy = "HumeAI",
                        Name = $"HumeAI Octave {String(voice, "name") ?? voiceId}", Description = String(voice, "description"),
                        Tags = ["voice", .. Array(Property(voice, "compatible_octave_models")).Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)] };
                }
                if (voices.ValueKind != JsonValueKind.Array || voices.GetArrayLength() == 0
                    || (Integer(Property(root, "total_pages")) is { } pages ? page + 1 >= pages : voices.GetArrayLength() < 100)) break;
            }
        }
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = Build(request, false);
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "v0/tts", plan.Body, Auth(key), headers, Json, ct);
        var first = Array(Property(raw, "generations")).FirstOrDefault();
        var audio = new ByteArrayContent(Decode(String(first, "audio")));
        audio.Headers.ContentType = new(Mime(plan.Format));
        var metadata = ToObject(raw);
        foreach (var generation in metadata["generations"]!.AsArray()) (generation as JsonObject)?.Remove("audio");
        var responseBody = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(metadata, Json), key);
        if (!metadata.ContainsKey("headers")) metadata["headers"] = JsonSerializer.SerializeToNode(NativeHttp.SafeResponseMetadataHeaders(upstream), Json);
        return new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, metadata))
        {
            RequestBody = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(plan.Body, Json), key), ResponseBody = responseBody,
            ResponseHeaders = NativeHttp.SafeResponseMetadataHeaderValues(upstream)
        };
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync(Build(request, true), request.Model, headers, false, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 }) throw new ProviderRequestException("HumeAI requires text parts.");
        if (request.OutputFormat?.Rate is not null) throw new ProviderRequestException("HumeAI does not support choosing a sample rate.");
        SpeechPlan? first = null;
        var utterances = new JsonArray();
        foreach (var part in request.Text)
        {
            var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Reserved);
            foreach (var pair in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, Reserved)) options[pair.Key] = pair.Value;
            var plan = Build(new AudioSpeechRequest { Model = request.Model, Input = part.Text,
                Voice = part.Voice ?? request.Voice, Instructions = request.Instructions, Speed = request.Speed,
                ResponseFormat = request.OutputFormat?.Type, AdditionalProperties = options }, true);
            utterances.Add(plan.Body["utterances"]![0]!.DeepClone());
            plan.Body.Remove("utterances");
            if (first is not null && !JsonNode.DeepEquals(first.Body, plan.Body))
                throw new ProviderRequestException("HumeAI request-level options must agree across speech text parts.");
            first ??= plan;
        }
        first!.Body["utterances"] = utterances;
        return StreamAsync(first, request.Model, headers, request.IncludeRawChunks == true, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamAsync(SpeechPlan plan, string model,
        IReadOnlyDictionary<string, string> headers, bool rawChunks, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, "v0/tts/stream/json") { Content = JsonContent.Create(plan.Body, options: Json) };
        Auth(RequiredKey(credentials, Id))(request.Headers);
        request.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var responseHeaders = response.Headers.Concat(response.Content.Headers)
            .ToDictionary(x => x.Key, x => (string?)string.Join(", ", x.Value), StringComparer.OrdinalIgnoreCase);
        yield return new SpeechStreamStartPart { Warnings = plan.Warnings };
        yield return new SpeechResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders).ToDictionary(x => x.Key, x => x.Value!) };
        var received = false;
        var timestamps = new List<JsonElement>();
        Dictionary<string, JsonElement>? last = null;
        await foreach (var frame in ReadFramesAsync(response, ct))
        {
            if (String(frame, "type") == "error") throw new IOException("HumeAI reported a streaming speech error.");
            if (rawChunks) yield return new SpeechRawPart { RawValue = frame };
            var data = String(frame, "audio");
            if (data is null)
            {
                if (timestamps.Count < 10000) timestamps.Add(frame);
                continue;
            }
            _ = Decode(data);
            received = true;
            var metadata = ToObject(frame);
            metadata.Remove("audio");
            last = NativeMediaOptions.Metadata(Id, metadata);
            yield return new SpeechAudioPart { Audio = data, AudioFormat = new() { Type = Mime(plan.Format) }, ProviderMetadata = last };
        }
        if (!received) throw new IOException("HumeAI returned no speech audio.");
        yield return new SpeechFinishPart { ProviderMetadata = timestamps.Count == 0 ? last : NativeMediaOptions.Metadata(Id, new
        { last_audio_event = last![Id], events = timestamps }) };
    }

    private static async IAsyncEnumerable<JsonElement> ReadFramesAsync(HttpResponseMessage response, [EnumeratorCancellation] CancellationToken ct)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not ("text/event-stream" or "application/json" or "application/x-ndjson"))
            throw new IOException("HumeAI returned an unsupported speech stream content type.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line?.StartsWith("event:", StringComparison.Ordinal) == true && line[6..].Trim() == "error")
                throw new IOException("HumeAI reported a streaming speech error.");
            if (line?.StartsWith("data:", StringComparison.Ordinal) == true) { lines.Add(line[5..].TrimStart()); continue; }
            if (mediaType != "text/event-stream" && !string.IsNullOrWhiteSpace(line)) lines.Add(line);
            else if (!string.IsNullOrEmpty(line)) continue;
            if (lines.Count > 0)
            {
                var data = string.Join('\n', lines).Trim();
                lines.Clear();
                if (data == "[DONE]") yield break;
                using var doc = JsonDocument.Parse(data);
                yield return doc.RootElement.Clone();
            }
            if (line is null) yield break;
        }
    }

    private static SpeechPlan Build(AudioSpeechRequest request, bool stream)
    {
        var model = request.Model.Split('/');
        if (!model[0].Equals(Octave, StringComparison.OrdinalIgnoreCase) || model.Length is not (1 or 3) || model.Any(string.IsNullOrWhiteSpace))
            throw new ProviderRequestException("HumeAI speech requires octave or octave/{voiceProvider}/{voiceId}.");
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("HumeAI requires non-empty text.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        var body = new JsonObject();
        foreach (var (name, value) in options) body[name] = Copy(value);
        string? Take(string name) { body.Remove(name, out var value); return value is JsonValue text && text.TryGetValue<string>(out var s) ? s : null; }
        var format = (request.ResponseFormat ?? Take("output_format") ?? "mp3").Trim().ToLowerInvariant() switch
        { "mpeg" or "mpga" => "mp3", "wave" => "wav", var value => value };
        body.Remove("output_format");
        _ = Mime(format);
        var voiceId = First(model.Length == 3 ? model[2] : null, request.Voice, Take("voice_id"));
        var voiceName = Take("voice_name");
        var source = VoiceProvider(First(model.Length == 3 ? model[1] : null, Take("voice_provider")));
        var utterance = new JsonObject { ["text"] = request.Input };
        if (First(voiceId, voiceName) is { } voice)
        {
            var reference = new JsonObject { [voiceId is null ? "name" : "id"] = voice };
            if (source is not null) reference["provider"] = source;
            utterance["voice"] = reference;
        }
        if (First(request.Instructions, Take("description")) is { } description) utterance["description"] = description;
        if (request.Speed is { } speed) utterance["speed"] = JsonSerializer.SerializeToNode(speed);
        if (body.Remove("trailing_silence", out var silence)) utterance["trailing_silence"] = silence;
        if (Take("context_generation_id") is { Length: > 0 } generation) body["context"] = new JsonObject { ["generation_id"] = generation };
        if (body.Remove("context_utterances", out var context) && body["context"] is null && context is JsonArray previous)
        {
            foreach (var item in previous.OfType<JsonObject>())
            {
                item.Remove("voice_id", out var priorId);
                item.Remove("voice_name", out var priorName);
                item.Remove("voice_provider", out var priorProvider);
                if (item["voice"] is null && (priorId ?? priorName) is { } priorVoice)
                {
                    var reference = new JsonObject { [priorId is null ? "name" : "id"] = priorVoice };
                    if (priorProvider is JsonValue value && value.TryGetValue<string>(out var provider)) reference["provider"] = VoiceProvider(provider);
                    item["voice"] = reference;
                }
            }
            body["context"] = new JsonObject { ["utterances"] = previous };
        }
        var instant = body["instant_mode"] is not JsonValue flag || !flag.TryGetValue<bool>(out var enabled) || enabled;
        if ((stream && instant || body["version"]?.ToString() == "2") && utterance["voice"] is null)
            throw new ProviderRequestException("HumeAI instant streaming and Octave 2 require a voice.");
        if (stream && instant && Integer(options.GetValueOrDefault("num_generations")) is > 1)
            throw new ProviderRequestException("HumeAI instant streaming supports one generation.");
        if (stream) body["instant_mode"] = instant;
        else if (instant) body.Remove("instant_mode");
        body["utterances"] = new JsonArray(utterance);
        body["format"] = new JsonObject { ["type"] = format };
        var warnings = new List<object>();
        if (options.ContainsKey("language")) { body.Remove("language"); warnings.Add(new { type = "unsupported", feature = "language" }); }
        return new(body, format, warnings);
    }

    private static string? First(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
    private static int? Integer(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    private static string? VoiceProvider(string? value) => value?.Trim().Replace('-', '_').ToUpperInvariant() switch
    { "HUME" or "HUMEAI" => "HUME_AI", "CUSTOM" or "CUSTOMVOICE" => "CUSTOM_VOICE", var source => source };
    private static string Mime(string format) => format switch
    { "mp3" => "audio/mpeg", "wav" => "audio/wav", "pcm" => "audio/pcm", _ => throw new ProviderRequestException("HumeAI supports mp3, wav, and pcm.") };
    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("X-Hume-Api-Key", key);
    private static byte[] Decode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > ((MaxAudio + 2) / 3) * 4)
            throw new JsonException("HumeAI returned missing or oversized audio.");
        try { return Convert.FromBase64String(value); }
        catch (FormatException ex) { throw new JsonException("HumeAI returned invalid base64 audio.", ex); }
    }
    private sealed record SpeechPlan(JsonObject Body, string Format, List<object> Warnings);
}
