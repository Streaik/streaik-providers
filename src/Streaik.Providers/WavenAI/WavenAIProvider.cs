using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.WavenAI;

public static class WavenAIRegistration
{
    public static IServiceCollection AddWavenAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WavenAIProvider.Id, "https://waven.ai/api/v1/");
        return services.AddProvider<WavenAIProvider>(WavenAIProvider.Id, "X-Waven-Retain-Audio", "Idempotency-Key");
    }
}

internal sealed partial class WavenAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "wavenai";
    private const int AudioLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "text", "input", "file", "stream", "stream_format" };
    private static readonly string[] NativeHeaders = ["X-Waven-Retain-Audio", "Idempotency-Key"];
    private readonly CompatibleTranscriptionEndpoints nativeTranscriptions = new(clients, credentials, Id, path: "audio/transcriptions", encodeNestedMultipart: true);

    public bool IsSpeechModel(string model) => model.Split('/', 2)[0] is "kokoro" or "chatterbox";
    public bool IsTranscriptionModel(string model) => model is "auto" or "parakeet" or "voxtral";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var (id, name, description) in new[] {
            ("kokoro", "Kokoro", "Stock-voice speech synthesis with speed control and long-form narration."),
            ("chatterbox", "Chatterbox", "Multilingual speech synthesis with consent-based reference audio or saved gallery voices."),
            ("auto", "Auto Transcription", "Automatic language detection and routing to Parakeet or Voxtral."),
            ("parakeet", "Parakeet", "English transcription with segment and optional word timestamps."),
            ("voxtral", "Voxtral", "Multilingual transcription without word alignments or captions.") })
            yield return new() { Id = id, OwnedBy = "WavenAI", Name = "WavenAI " + name, Description = description, Type = IsSpeechModel(id) ? "speech" : "transcription" };

        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.GetAsync<JsonElement>(client, "voices", _ => { }, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var voice in Array(Property(result, "voices")))
        {
            var engine = String(voice, "engine");
            var id = String(voice, "id");
            if (engine is not ("kokoro" or "chatterbox") || string.IsNullOrWhiteSpace(id) || !seen.Add($"{engine}/{id}")) continue;
            yield return new() { Id = $"{engine}/{id}", OwnedBy = "WavenAI", Type = "speech",
                Name = $"WavenAI {engine} - {String(voice, "display_name") ?? id}", Description = String(voice, "label"),
                Tags = new[] { "voice", String(voice, "language"), String(voice, "gender") }.OfType<string>().ToArray() };
        }
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = SpeechModel(request);
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        NativeMediaOptions.Set(fields, "model", model[0]);
        NativeMediaOptions.Set(fields, "text", request.Input);
        var voice = model.ElementAtOrDefault(1) ?? request.Voice;
        if (voice is not null && (model[0] != "chatterbox" || voice != "default"))
            NativeMediaOptions.Set(fields, model[0] == "chatterbox" ? "gallery_voice_id" : "speaker", voice);
        if (request.Speed is { } speed) NativeMediaOptions.Set(fields, "speed", speed);
        if (fields.TryGetValue("speed", out var nativeSpeed) && (nativeSpeed.ValueKind != JsonValueKind.Number ||
            !nativeSpeed.TryGetDouble(out var rate) || rate is < 0.25 or > 4))
            throw new ProviderRequestException("WavenAI speed must be between 0.25 and 4.");
        if (request.ResponseFormat is { } requested) NativeMediaOptions.Set(fields, "format", requested);
        var format = ReadFormat(fields);
        var longForm = Flag(fields, "long_form", remove: true) || request.Input.Length > 5000
            || new[] { "chunk_max_chars", "pause_ms", "allow_partial", "background" }.Any(fields.ContainsKey);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var form = Multipart(fields);
        var raw = await SendJsonAsync(client, HttpMethod.Post, longForm ? "generate-long" : "generate", form,
            NativeTransport(request.AdditionalProperties, headers), key, ct);
        if (Property(raw, "job_id").ValueKind != JsonValueKind.Undefined)
            raw = await WaitAsync(client, "generate-long/jobs", raw, key, ct);
        var result = Property(raw, "result") is { ValueKind: JsonValueKind.Object } nested ? nested : raw;
        var file = String(result, "file");
        var origin = new Uri("https://waven.ai/api/v1/");
        if (file is null || !Uri.TryCreate(origin, file, out var uri) || uri.Scheme != "https" || uri.Host != origin.Host
            || uri.Port != origin.Port || uri.UserInfo.Length != 0 || !uri.AbsolutePath.StartsWith("/api/v1/audio/", StringComparison.Ordinal)
            || uri.Fragment.Length != 0)
            throw new JsonException("WavenAI did not return an authenticated audio endpoint URL.");
        using var response = await SendAsync(client, HttpMethod.Get, uri.AbsoluteUri, null, "Bearer", key, EmptyHeaders, ct);
        var content = await ReadAudioAsync(response, format, ct);
        var safe = NativeMediaOptions.SafeResult(raw, key, uri.AbsoluteUri);
        if (uri.Query.Length != 0 && Copy(safe) is JsonObject metadata)
        {
            metadata.Remove("file");
            (metadata["result"] as JsonObject)?.Remove("file");
            safe = JsonSerializer.SerializeToElement(metadata, Json);
        }
        return new SpeechProviderResponse(content, new() { [Id] = safe });
    }

    internal async Task<HttpResponseMessage> SpeakOpenAIAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = SpeechModel(request);
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        NativeMediaOptions.Set(fields, "model", model[0]);
        NativeMediaOptions.Set(fields, "input", request.Input);
        if ((model.ElementAtOrDefault(1) ?? request.Voice) is { } voice) NativeMediaOptions.Set(fields, "voice", voice);
        if (request.ResponseFormat is { } format) NativeMediaOptions.Set(fields, "response_format", format);
        if (request.Speed is { } speed) NativeMediaOptions.Set(fields, "speed", speed);
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(fields, "instructions", instructions);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(fields, options: Json),
            "Bearer", RequiredKey(credentials, Id), headers, ct);
        return new SpeechProviderResponse(await ReadAudioAsync(response, request.ResponseFormat ?? "mp3", ct), null);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => request["stream"] == "true" ? throw new ProviderRequestException("WavenAI does not support HTTP transcription SSE.", 422)
            : nativeTranscriptions.NativeAsync(model, request, headers, ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, Controls);
        var queued = Flag(fields, "queued", remove: true);
        var diarize = Flag(fields, "diarize", remove: !queued);
        if (fields.TryGetValue("format", out var format) && (format.ValueKind != JsonValueKind.String || format.GetString() != "json"))
            throw new ProviderRequestException("WavenAI normalized transcription requires format=json.", 422);
        NativeMediaOptions.Set(fields, "model", model);
        if (!queued) NativeMediaOptions.Set(fields, "format", "json");
        else fields.Remove("format");
        if (language is not null) NativeMediaOptions.Set(fields, "language", language);
        var path = queued ? "stt/transcribe/jobs" : diarize ? "stt/transcribe/diarize" : "stt/transcribe";
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var form = Multipart(fields);
        AddFile(form, "file", audio, mediaType, fileName);
        var raw = await SendJsonAsync(client, HttpMethod.Post, path, form, NativeTransport(options, headers), key, ct);
        if (queued) raw = await WaitAsync(client, path, raw, key, ct);
        var result = queued ? Property(raw, diarize ? "diarization" : "result") : raw;
        var segments = Property(result, "segments");
        if (segments.ValueKind != JsonValueKind.Array) segments = Property(result, "utterances");
        var text = String(result, "text");
        if (text is null && segments.ValueKind != JsonValueKind.Array) throw new JsonException("WavenAI did not return a transcript.");
        var parsed = Array(segments).Select(segment => new TranscriptionSegment { Text = String(segment, "text") ?? "",
            StartSecond = Float(segment, "start") ?? 0, EndSecond = Float(segment, "end") ?? 0 }).ToArray();
        var safe = NativeMediaOptions.SafeResult(raw, key);
        return new() { Text = text ?? string.Join(" ", parsed.Select(s => s.Text)), Segments = parsed,
            Language = String(result, "detected_language") ?? String(result, "language"), DurationInSeconds = Float(result, "duration_seconds") ?? Float(result, "duration"),
            Warnings = new[] { "language_warning", "correction_denied" }.Where(name => String(result, name) is { Length: > 0 })
                .Select(name => (object)new { type = "other", message = ProviderErrorText.Sanitize(String(result, name), [key]) }).ToList(),
            Response = new() { Body = safe }, ProviderMetadata = new() { [Id] = safe } };
    }

    private string[] SpeechModel(AudioSpeechRequest request)
    {
        if (request.StreamFormat == "sse") throw new ProviderRequestException("WavenAI does not support HTTP speech SSE.", 422);
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input))
            throw new ProviderRequestException("WavenAI speech requires a Kokoro or Chatterbox model and nonempty text.");
        return request.Model.Split('/', 2);
    }

    private static string ReadFormat(Dictionary<string, JsonElement> fields)
        => !fields.TryGetValue("format", out var value) ? "wav" : value.ValueKind == JsonValueKind.String && value.GetString() is ("wav" or "mp3" or "ogg") and var format
            ? format : throw new ProviderRequestException("WavenAI native speech supports wav, mp3, and ogg.", 422);

    private static float? Float(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetSingle(out var parsed) && float.IsFinite(parsed) ? parsed : null;
}
