using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ShunyaLabs;

public static class ShunyaLabsRegistration
{
    public static IServiceCollection AddShunyaLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ShunyaLabsProvider.Id, "https://asrv2prod.shunyalabs.ai/");
        ProviderServiceCollectionExtensions.AddClient(services, ShunyaLabsProvider.Radiance, "https://ttsv2.shunyalabs.ai/");
        ProviderServiceCollectionExtensions.AddClient(services, ShunyaLabsTokens.Client, "https://app.shunyalabs.ai/");
        services.AddHttpClient(ShunyaLabsProvider.Id, client => client.Timeout = TimeSpan.FromMinutes(5));
        services.AddHttpClient(ShunyaLabsProvider.Radiance, client => client.Timeout = TimeSpan.FromMinutes(5));
        services.TryAddSingleton<ShunyaLabsTokens>();
        services.TryAddScoped(sp => new ShunyaLabsProvider(sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IProviderCredentials>(), sp.GetRequiredService<ShunyaLabsTokens>()));
        return services.AddProvider<ShunyaLabsProvider>(ShunyaLabsProvider.Id);
    }
}

public sealed class ShunyaLabsProvider : IModelListingProvider, INativeAudioSpeechProvider, IRawAudioTranscriptionProvider,
    ITranscriptionProvider, IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    public const string Id = "shunyalabs";
    internal const string Radiance = "shunyalabs-radiance";
    private const string RealtimeUrl = "wss://asrv2prod.shunyalabs.ai/v1/realtime";
    private const string SpeechPath = "v1/audio/speech";
    private const string TranscriptionsPath = "v1/audio/transcriptions";
    private static readonly HashSet<string> AsrOptions =
    [
        "model", "file", "url", "audio_base64", "stream", "response_format",
        "language", "language_code", "num_speakers",
        "boost_phrases", "boost_weight", "output_script",
        "nlp_analysis", "enable_intent_detection", "enable_sentiment_analysis", "enable_summarization",
        "enable_keyterm_normalization", "intent_choices", "summary_max_length", "keyterm_keywords", "hash_keywords",
        "profanity", "medical", "codeswitch", "speaker_id", "emotion"
    ];
    private readonly IHttpClientFactory clients;
    private readonly IProviderCredentials credentials;
    private readonly ShunyaLabsTokens tokens;

    internal ShunyaLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials, ShunyaLabsTokens tokens)
        => (this.clients, this.credentials, this.tokens) = (clients, credentials, tokens);

    public bool IsSpeechModel(string model) => model.StartsWith("radiance-", StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => model.StartsWith("horizon-", StringComparison.Ordinal);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var (client, path, field, type) in new[] { (Id, "languages", "models", "transcription"), (Radiance, "v1/models", "data", "speech") })
        {
            JsonElement catalog;
            try { catalog = await PublicAsync(client, path, ct); }
            catch (HttpRequestException) when (!ct.IsCancellationRequested) { continue; } // Servers are independent.
            foreach (var card in Array(Property(catalog, field)))
                if (String(card, "id") is { Length: > 0 } id && Property(card, "batch").ValueKind != JsonValueKind.False)
                    yield return new()
                    {
                        Id = id,
                        Name = String(card, "name") ?? id,
                        Type = type,
                        OwnedBy = Id,
                        Description = String(card, "description"),
                        Tags = type == "transcription" && SupportsRealtime(card) ? ["realtime"] : null
                    };
        }
    }

    public Task<JsonElement> GetLanguagesAsync(CancellationToken ct) => PublicAsync(Id, "languages", ct);
    public Task<JsonElement> GetSpeechModelsAsync(CancellationToken ct) => PublicAsync(Radiance, "v1/models", ct);

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Shunya Labs realtime requires a Horizon transcription model.", 422);
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var options = RealtimeOptions.Read(request, Id);
        if (options.Any(item => item.Key != "expires_in"))
            throw new ProviderRequestException("Shunya Labs token options support expires_in only.", 422);
        int? expiresIn = null;
        if (options.TryGetPropertyValue("expires_in", out var requested))
        {
            if (requested is not JsonValue expiry || !expiry.TryGetValue<int>(out var seconds) || seconds is < 1 or > 86400)
                throw new ProviderRequestException("Shunya Labs expires_in must be an integer from 1 to 86400 seconds.", 422);
            expiresIn = seconds;
        }
        var payload = expiresIn is null ? new JsonObject() : new JsonObject { ["expires_in"] = expiresIn.Value };

        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var result = await NativeHttp.PostAsync<JsonObject, JsonElement>(client, "auth/token", payload, NativeHttp.Bearer(key), headers, Json, ct);
        var token = RealtimeOptions.Required(result, "token", key);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Property(result, "expires_at") is not { ValueKind: JsonValueKind.Number } expiryAt || !expiryAt.TryGetInt64(out var expiresAt)
            || expiresAt <= now || expiresAt > now + 86400)
            throw new ProviderRequestException("Shunya Labs returned an invalid realtime token expiry.", 502);
        if (Property(result, "expires_in") is { ValueKind: JsonValueKind.Number } ttl && (!ttl.TryGetInt32(out var ttlSeconds) || ttlSeconds is < 1 or > 86400))
            throw new ProviderRequestException("Shunya Labs returned an invalid realtime token lifetime.", 502);
        return new() { Token = token, ExpiresAt = expiresAt, Url = RealtimeUrl };
    }

    public async Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Copy(request)!.AsObject();
        body["model"] = model;
        return await SpeakCoreAsync(body, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var audio = await SpeakCoreAsync(HttpSpeechMedia.SpeechPayload(Id, request), ct);
        return HttpSpeechMedia.Speech(Id, audio);
    }

    private async Task<HttpResponseMessage> SpeakCoreAsync(JsonObject body, CancellationToken ct)
    {
        using var client = clients.CreateClient(Radiance);
        using var content = JsonContent.Create(body, options: Json);
        return await tokens.SendAsync(client, HttpMethod.Post, SpeechPath, RequiredKey(credentials, Id), content, true, ct);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var sources = request.Files.Count + (string.IsNullOrWhiteSpace(request["url"]) ? 0 : 1)
            + (string.IsNullOrWhiteSpace(request["audio_base64"]) ? 0 : 1);
        if (sources != 1) throw new ProviderRequestException("Supply exactly one of 'file', 'url', or 'audio_base64'.");
        using var client = clients.CreateClient(Id);
        using var content = HttpSpeechMedia.NativeForm(request, model);
        return await tokens.SendAsync(client, HttpMethod.Post, TranscriptionsPath, RequiredKey(credentials, Id), content, true, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, AsrOptions, legacyMetadata: true);
        if (language is { Length: > 0 } && !fields.ContainsKey("language_code") && !fields.ContainsKey("language"))
            NativeMediaOptions.Set(fields, "language_code", language);
        // The SDK exposes rich metadata; native HTTP preserves Shunya's default minimal response.
        fields.TryAdd("response_format", JsonSerializer.SerializeToElement("verbose_json"));
        using var form = HttpSpeechMedia.SdkForm(model, audio, mediaType, fileName, fields);
        using var client = clients.CreateClient(Id);
        using var response = await tokens.SendAsync(client, HttpMethod.Post, TranscriptionsPath, RequiredKey(credentials, Id), form, audio.CanSeek, ct);
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return HttpSpeechMedia.Transcript(Id, result, String(result, "text") ?? throw new JsonException("Shunya Labs returned no transcription text."),
            String(result, "detected_language"), HttpSpeechMedia.Number(result, "audio_duration"),
            HttpSpeechMedia.Segments(Property(result, "segments"), "start", "end"), response);
    }

    public Task<JsonElement> RegisterSpeakerAsync(string name, IFormFile file, string? project, CancellationToken ct)
        => SpeakerAsync(HttpMethod.Post, "register", name, project, file, ct);

    public Task<JsonElement> DeleteSpeakerAsync(string name, string? project, CancellationToken ct)
        => SpeakerAsync(HttpMethod.Delete, "delete", name, project, null, ct);

    private async Task<JsonElement> SpeakerAsync(HttpMethod method, string action, string name, string? project, IFormFile? file, CancellationToken ct)
    {
        using var content = new MultipartFormDataContent { { new StringContent(name), "name" } };
        if (project is not null) content.Add(new StringContent(project), "project");
        if (file is not null) AddFile(content, "file", file);
        using var client = clients.CreateClient(Id);
        using var response = await tokens.SendAsync(client, method, $"v1/speakers/{action}", RequiredKey(credentials, Id), content, true, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private async Task<JsonElement> PublicAsync(string clientName, string path, CancellationToken ct)
    {
        using var client = clients.CreateClient(clientName);
        return await NativeHttp.GetAsync<JsonElement>(client, path, _ => { }, ct);
    }

    private static bool SupportsRealtime(JsonElement card) => Array(Property(card, "languages")).Any(language => Property(language, "streaming").ValueKind == JsonValueKind.True);
}
