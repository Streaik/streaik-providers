using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class SuisseSpeechRegistration
{
    public static IServiceCollection AddSuisseSpeech(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SuisseSpeechProvider.Id, "https://api.suisse-speech.ch/");
        return services.AddProvider<SuisseSpeechProvider>(SuisseSpeechProvider.Id);
    }
}

internal sealed class SuisseSpeechProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    internal const string Id = "suissespeech";
    internal const string Agent = "voice-agent-realtime";
    private const string Speech = "text-to-speech-batch", Transcription = "speech-to-text-batch";
    private const string Socket = "wss://api.suisse-speech.ch/v1/agent/stream";
    private static readonly string[] SuisseHeaders = ["X-Suisse-Request-Id", "X-Suisse-Audio-Duration", "X-Suisse-Audio-Encoding", "X-Suisse-Audio-Sample-Rate", "X-Suisse-Voice", "X-Suisse-Cache", "X-Suisse-Cache-Expires", "X-Suisse-Environment"];
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "input", "text", "response_format", "stream_format", "stream", "instructions", "sample_rate" };
    private static readonly HashSet<string> SttFields = new(StringComparer.Ordinal)
        { "lang", "vocabulary", "swiss_german_detection", "variety_detection", "conversation_id" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        using var client = clients.CreateClient(Id);
        var capabilities = await NativeHttp.GetAsync<JsonElement>(client, "v1/capabilities", Auth(key), ct);
        yield return Card(Speech, "SuisseSpeech Batch", "speech");
        yield return Card(Transcription, "SuisseSpeech File Transcription", "transcription");
        if (Property(Property(capabilities, "agent"), "enabled_for_your_account").ValueKind == JsonValueKind.True)
            yield return Card(Agent, "SuisseSpeech Voice Agent", "audio", ["realtime", "agent"]);

        var tts = Property(capabilities, "text_to_speech");
        var engines = Array(Property(tts, "models")).Where(model => Array(Property(model, "modes"))
                .Any(mode => (mode.ValueKind == JsonValueKind.String ? mode.GetString() : String(mode, "id")) == "batch"))
            .Select(model => String(model, "id")).OfType<string>().Where(model => model is "studio" or "swift").Distinct().ToArray();
        // Older capability documents describe batch mode globally and default to Studio.
        if (Property(tts, "models").ValueKind != JsonValueKind.Array) engines = ["studio"];
        foreach (var engine in engines)
            yield return Card(engine, $"SuisseSpeech {engine}", "speech");

        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "v1/tts/voices", Auth(key), ct);
        foreach (var voice in Array(Property(catalog, "voices")))
        {
            if (String(voice, "id") is not { } id || !VoiceId(id) || id.Contains(key, StringComparison.Ordinal)) continue;
            var name = String(SafeResult(voice, key), "name") ?? id;
            foreach (var engine in engines)
                yield return Card($"{engine}/{id}", $"{name} · {engine}", "speech", ["voice"]);
        }
    }

    public bool IsSpeechModel(string model) => model == Speech || ParseSpeech(model) is not null;
    public bool IsTranscriptionModel(string model) => model == Transcription;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = Read(Id, request.AdditionalProperties, SpeechControls);
        var selected = request.Model == Speech ? (Engine: Text(options, "model") ?? "studio", Voice: (string?)null)
            : ParseSpeech(request.Model) ?? throw new ProviderRequestException("Choose a SuisseSpeech batch speech model.", 422);
        if (selected.Engine is not ("studio" or "swift")) throw new ProviderRequestException("Choose Studio or Swift.", 422);
        Set(options, "model", selected.Engine);
        Set(options, "text", request.Input);
        if ((selected.Voice ?? Text(options, "voice") ?? request.Voice) is { Length: > 0 } voice) Set(options, "voice", voice);
        if (request.Speed is { } speed) options.TryAdd("speed", JsonSerializer.SerializeToElement(speed));
        if (!string.IsNullOrWhiteSpace(request.Instructions)) options.TryAdd("style", JsonSerializer.SerializeToElement(request.Instructions));
        if (!options.ContainsKey("format") && request.ResponseFormat is { Length: > 0 } format)
            Set(options, "format", format.ToLowerInvariant() switch { "pcm" or "audio/pcm" => "pcm16", "audio/mpeg" => "mp3", "audio/ogg" => "opus", "audio/wav" => "wav", var value => value });
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        using var message = NativeHttp.Post("v1/tts", options, Auth(key), headers, Json, Text(options, "output") == "json" ? "application/json" : "*/*");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var safeHeaders = HttpSpeechAudio.Headers(response, key, SuisseHeaders);
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var payload = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            var audio = Property(payload, "audio");
            if (Property(audio, "data") is not { ValueKind: JsonValueKind.String } data || !data.TryGetBytesFromBase64(out var bytes)
                || bytes.Length == 0 || !MediaTypeHeaderValue.TryParse(String(audio, "media_type"), out var mime)
                || !(mime.MediaType!.StartsWith("audio/", StringComparison.Ordinal) || mime.MediaType == "application/octet-stream"))
                throw new JsonException("SuisseSpeech did not return valid audio.");
            var raw = Copy(payload)!.AsObject();
            raw["audio"]!.AsObject().Remove("data");
            var metadata = SafeResult(JsonSerializer.SerializeToElement(raw), key);
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = mime;
            safeHeaders["Content-Type"] = mime.ToString();
            return new SpeechProviderResponse(content, HttpFileTranscription.Metadata(Id, metadata, safeHeaders))
            { ResponseBody = metadata, ResponseHeaders = safeHeaders };
        }
        var encoding = safeHeaders.GetValueOrDefault("X-Suisse-Audio-Encoding") ?? Text(options, "format") ?? "mp3";
        var rate = int.TryParse(safeHeaders.GetValueOrDefault("X-Suisse-Audio-Sample-Rate"), CultureInfo.InvariantCulture, out var hz) ? hz : (int?)null;
        return HttpSpeechAudio.Take(response, Id, safeHeaders, encoding, rate, encoding);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Choose SuisseSpeech file transcription.", 422);
        var fields = Read(Id, options, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        using var form = new MultipartFormDataContent();
        var body = new JsonObject();
        foreach (var (name, value) in fields.Where(field => SttFields.Contains(field.Key))) body[name] = Copy(value);
        if (!body.ContainsKey("lang") && (language ?? Text(fields, "language")) is { Length: > 0 } lang) body["lang"] = lang;
        AddFields(form, body);
        AddFile(form, "audio", audio, mediaType, fileName);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/stt") { Content = form };
        Auth(key)(message.Headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var safe = HttpSpeechAudio.Headers(response, key, SuisseHeaders);
        return new() { Text = String(raw, "text") ?? throw new JsonException("Missing SuisseSpeech transcript."),
            Language = String(raw, "lang"), DurationInSeconds = HttpFileTranscription.Number(raw, "duration_s"),
            Segments = HttpFileTranscription.Timings(raw, "words", "w"), ProviderMetadata = HttpFileTranscription.Metadata(Id, raw, safe),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw, Headers = safe } };
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != Agent) throw new ProviderRequestException("Choose a SuisseSpeech voice agent.");
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var body = RealtimeOptions.Read(request, Id);
        if (body.Any(option => option.Key is not ("session" or "lock")))
            throw new ProviderRequestException("SuisseSpeech token options accept session presets and lock only.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.PostAsync<JsonObject, JsonElement>(client, "v1/agent/tokens", body, Auth(key), new Dictionary<string, string>(), Json, ct);
        var token = RealtimeOptions.Required(result, "token", key);
        var expiry = RealtimeOptions.ReadDate(String(result, "expires_at"))?.ToUnixTimeSeconds();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!Regex.IsMatch(token, @"\Asat_[A-Za-z0-9_-]{32}\z") || token.Contains(key, StringComparison.Ordinal) || expiry is null || expiry <= now || expiry > now + 65)
            throw new JsonException("SuisseSpeech returned an invalid voice token.");
        return new() { Token = token, ExpiresAt = expiry, Url = Socket };
    }

    private static (string Engine, string? Voice)? ParseSpeech(string model)
    {
        var parts = model.Split('/', 2);
        return parts[0] is "studio" or "swift" && (parts.Length == 1 || VoiceId(parts[1])) ? (parts[0], parts.Length == 2 ? parts[1] : null) : null;
    }
    private static bool VoiceId(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,128}\z");
    private static string? Text(Dictionary<string, JsonElement> fields, string name) => fields.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static Model Card(string id, string name, string type, string[]? tags = null) => new() { Id = id, Name = name, Type = type, Tags = tags, OwnedBy = "SuisseSpeech" };
    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("X-API-Key", key);
}
