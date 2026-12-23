using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class HamsaRegistration
{
    public static IServiceCollection AddHamsa(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HamsaProvider.Id, HamsaProvider.ApiOrigin + "/");
        return services.AddProvider<HamsaProvider>(HamsaProvider.Id);
    }
}

internal sealed class HamsaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    internal const string Id = "hamsa";
    internal const string ApiOrigin = "https://api.tryhamsa.com";
    private const string AgentPrefix = "agents/";
    private const int MaxAudioBytes = 25 * 1024 * 1024;
    private static readonly string[] SpeechModels = ["default", "hamsa-tts-en"];
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "text", "input", "voice", "response_format", "outputFormat", "stream_format", "stream", "speed", "instructions", "projectId" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "audioBase64", "audio", "file", "response_format", "stream", "timestamp_granularities", "timestamp_granularities[]", "projectId" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key) || key.StartsWith("pk_", StringComparison.Ordinal)) yield break;
        foreach (var model in SpeechModels) yield return Card($"tts/{model}", $"Hamsa Speech ({model})", "speech");
        yield return Card("stt/s4", "Hamsa STT S4", "transcription");
        yield return Card("stt/s3", "Hamsa STT S3", "transcription");

        using var client = clients.CreateClient(Id);
        if (await DiscoverAsync(client, "v2/tts/voices/catalog", key, ct) is { } catalog)
        {
            var seen = new HashSet<Guid>();
            foreach (var voice in Items(catalog, "voices"))
            {
                if (!TryId(String(voice, "id"), out var id) || !seen.Add(id)) continue;
                var name = Label(voice, "name", key) ?? id.ToString("D");
                var language = Label(voice, "language", key);
                foreach (var model in SpeechModels)
                    yield return Card($"tts/{model}/{id:D}", $"{name} · {model}", "speech", ["voice"], language);
            }
        }

        // Legacy keys cannot mint web call tokens. Hamsa scopes the list and owns call eligibility.
        if (!key.StartsWith("sk_", StringComparison.Ordinal)) yield break;
        const int take = 30;
        var agents = new HashSet<Guid>();
        for (var page = 1; ; page++)
        {
            if (await DiscoverAsync(client, $"v2/voice-agents?skip={page}&take={take}", key, ct) is not { } result) yield break;
            var data = ResultData(result, "agent list");
            var entries = Items(data, "voiceAgents");
            var total = Property(data, "total");
            if (total.ValueKind != JsonValueKind.Number || !total.TryGetInt32(out var count) || count < 0)
                throw new JsonException("Hamsa did not return an agent count.");
            var rows = 0;
            foreach (var entry in entries)
            {
                rows++;
                if (!TryId(String(entry, "id"), out var id) || !agents.Add(id)) continue;
                yield return Card($"{AgentPrefix}{id:D}", Label(entry, "name", key) ?? id.ToString("D"), "audio", ["realtime"]);
            }
            if (rows == 0 || (long)page * take >= count) yield break;
        }
    }

    public bool IsSpeechModel(string model) => ParseSpeechModel(model) is not null;
    public bool IsTranscriptionModel(string model) => model is "stt/s4" or "stt/s3";

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (model, preset) = ParseSpeechModel(request.Model) ?? throw new ProviderRequestException("Choose a Hamsa speech model.", 422);
        if (request.ResponseFormat?.ToLowerInvariant() is not (null or "" or "wav" or "audio/wav" or "audio/x-wav" or "audio/wave"))
            throw new ProviderRequestException("Hamsa speech returns WAV audio.", 422);
        if (request.Speed is not (null or 1) || !string.IsNullOrWhiteSpace(request.Instructions))
            throw new ProviderRequestException("Hamsa speech uses provider-native style options, not speed or instructions.", 422);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 2000)
            throw new ProviderRequestException("Hamsa speech requires 1–2,000 characters.", 422);

        var body = Read(Id, request.AdditionalProperties, SpeechControls);
        var voice = preset ?? TextOption(body, "voiceId") ?? request.Voice;
        if (!TryId(voice, out var voiceId)) throw new ProviderRequestException("Select a Hamsa catalog voice or supply its UUID.", 422);
        // The compatible language field is an alias for Hamsa's dialect override, not a native field.
        if (body.Remove("language", out var language) && !body.ContainsKey("dialect") && language.ValueKind != JsonValueKind.Null)
        {
            var dialect = (language.ValueKind == JsonValueKind.String ? language.GetString()?.ToLowerInvariant() : null) switch
            {
                "ar-ps" or "pls" => "pls", "ar-eg" or "egy" => "egy", "ar-sy" or "syr" => "syr", "ar-iq" or "irq" => "irq",
                "ar-jo" or "jor" => "jor", "ar-lb" or "leb" => "leb", "ar-sa" or "ksa" => "ksa", "ar-ae" or "uae" => "uae",
                "ar-bh" or "bah" => "bah", "ar-qa" or "qat" => "qat", "ar-kw" or "kuw" => "kuw", "ar-om" or "oma" => "oma",
                "ar" or "msa" => "msa", "en" or "en-us" or "eng" => "eng",
                _ => throw new ProviderRequestException("Choose a Hamsa speech dialect.", 422)
            };
            Set(body, "dialect", dialect);
        }
        Set(body, "text", request.Input);
        Set(body, "model", model);
        Set(body, "voiceId", voiceId.ToString("D"));
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("v3/realtime/connector/tts-stream", body, Auth(key), headers, Json, "audio/wav");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        if (response.Content.Headers.ContentType?.MediaType != "audio/wav" || response.Content.Headers.ContentLength == 0)
            throw new IOException("Hamsa did not return WAV audio.");
        var rate = TextOption(body, "sampleRate") == "16k" ? 16000 : 8000;
        return HttpSpeechAudio.Take(response, Id, HttpSpeechAudio.Headers(response, key), "wav", rate, "pcm_s16le");
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Choose a Hamsa transcription model.", 422);
        if (mediaType.Split(';', 2)[0].Trim().ToLowerInvariant() is not ("audio/wav" or "audio/wave" or "audio/x-wav" or "audio/vnd.wave" or "application/octet-stream" or ""))
            throw new ProviderRequestException("Hamsa transcription accepts WAV audio only.", 415);
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        while (await audio.ReadAsync(chunk, ct) is > 0 and var read)
        {
            if (buffer.Length + read > MaxAudioBytes) throw new ProviderRequestException("Audio exceeds the upload limit.", 413);
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.GetBuffer();
        if (buffer.Length < 12 || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new ProviderRequestException("Hamsa transcription requires a WAV file.", 415);
        var body = Read(Id, options, TranscriptionControls);
        if (!string.IsNullOrWhiteSpace(language)) Set(body, "language", language);
        Set(body, "model", model[4..]);
        Set(body, "audioBase64", Convert.ToBase64String(bytes, 0, (int)buffer.Length));

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("v1/realtime/stt", body, Auth(key), headers, Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var text = String(ResultData(raw, "transcript"), "text") ?? throw new JsonException("Hamsa did not return a transcript.");
        var safe = HttpSpeechAudio.Headers(response, key);
        return new() { Text = text, Segments = [], Language = TextOption(body, "language") ?? "ar",
            ProviderMetadata = HttpFileTranscription.Metadata(Id, raw, safe),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw, Headers = safe } };
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!model.StartsWith(AgentPrefix, StringComparison.Ordinal) || !TryId(model[AgentPrefix.Length..], out var agent))
            throw new ProviderRequestException("Choose a Hamsa agent model.", 400);
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var body = RealtimeOptions.Read(request, Id);
        if (body.Any(option => option.Key is not ("versionRef" or "environmentId" or "callerKey" or "isChatOnly"))
            || body.TryGetPropertyValue("isChatOnly", out var chat) && chat?.GetValueKind() != JsonValueKind.False)
            throw new ProviderRequestException("Use Hamsa voice-call options. The selected model fixes the agent and voice mode.", 400);
        body["voiceAgentId"] = agent.ToString("D");
        var key = RequiredKey(credentials, Id);
        if (!key.StartsWith("sk_", StringComparison.Ordinal))
            throw new ProviderRequestException("Hamsa call tokens require a server-side secret API key.", 403);
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("v1/voice-agents/call-token", body, Auth(key), new Dictionary<string, string>(), Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, message, ct, error => String(error, "messageKey") is { } code ? $"Hamsa refused the call token ({code})." : null);
        var data = ResultData(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), "call token");
        var token = String(data, "callToken");
        var expiry = RealtimeOptions.ReadDate(String(data, "expiresAt"))?.ToUnixTimeSeconds();
        if (token is not { Length: > 3 and <= 4096 } || !token.StartsWith("ct_", StringComparison.Ordinal)
            || token.Any(c => c is < '!' or > '~') || token.Contains(key, StringComparison.Ordinal)
            || expiry is null || expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new JsonException("Hamsa returned an invalid or expired call token.");
        return new() { Token = token, ExpiresAt = expiry, Url = ApiOrigin };
    }

    private static async Task<JsonElement?> DiscoverAsync(HttpClient client, string path, string key, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, path);
        Auth(key)(message.Headers);
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        // A limited key may have permission for only one of the two discovery endpoints.
        if (response.StatusCode == HttpStatusCode.Forbidden) return null;
        await NativeHttp.EnsureSuccessAsync(response, message, client.DefaultRequestHeaders, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static (string Model, string? Voice)? ParseSpeechModel(string value)
    {
        var parts = value.Split('/', 3);
        return parts.Length >= 2 && parts[0] == "tts" && SpeechModels.Contains(parts[1]) && (parts.Length == 2 || TryId(parts[2], out _))
            ? (parts[1], parts.Length == 3 ? parts[2] : null) : null;
    }

    private static bool TryId(string? value, out Guid id) => Guid.TryParseExact(value, "D", out id) && id != Guid.Empty;
    private static string? Label(JsonElement value, string name, string key)
        => String(value, name) is { } text && !string.IsNullOrWhiteSpace(text) && !text.Contains(key, StringComparison.Ordinal) ? text : null;
    private static string? TextOption(Dictionary<string, JsonElement> body, string name)
        => body.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static JsonElement.ArrayEnumerator Items(JsonElement result, string name)
        => Property(result, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : throw new JsonException($"Hamsa did not return '{name}'.");
    private static JsonElement ResultData(JsonElement result, string operation)
        => Property(result, "success").ValueKind == JsonValueKind.True && Property(result, "data") is { ValueKind: JsonValueKind.Object } data
            ? data : throw new JsonException($"Hamsa did not return a successful {operation}.");
    private static Model Card(string id, string name, string type, string[]? tags = null, string? description = null)
        => new() { Id = id, Name = name, Type = type, Tags = tags, OwnedBy = "Hamsa", Description = description };
    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Authorization = new("Token", key);
}
