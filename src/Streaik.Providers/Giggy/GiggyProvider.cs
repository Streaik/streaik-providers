using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class GiggyRegistration
{
    public static IServiceCollection AddGiggy(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GiggyProvider.Id, "https://api.giggy.ai/v1/");
        PublicMediaDelivery.AddClient(services, GiggyProvider.Assets);
        return services.AddProvider<GiggyProvider>(GiggyProvider.Id, "Idempotency-Key", "Prefer");
    }
}

internal sealed partial class GiggyProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatAudioRoutingProvider, IStreamingSpeechProvider, ITranscriptionProvider, IRealtimeTokenProvider
{
    internal const string Id = "giggy", Speech = "giggyspeech", Transcription = "giggy-stt", Assets = "giggy-assets";
    private const string Socket = "wss://api.giggy.ai/v1/";
    private static readonly HashSet<string> NoFields = [];

    public bool IsSpeechModel(string model) => model == Speech || ModelVoice(model) is not null;
    public bool IsTranscriptionModel(string model) => model == Transcription;
    private static string? ModelVoice(string model) => model.StartsWith(Speech + "/", StringComparison.Ordinal) ? Uuid(model[(Speech.Length + 1)..]) : null;
    private static string? Uuid(string? value) => Guid.TryParseExact(value, "D", out var id) ? id.ToString("D") : null;
    private string Key() => RequiredKey(credentials, Id);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct)) yield return model;
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, limit) in new[] { ("voices", 100), ("my-voices", 20) })
        {
            var pageIds = new HashSet<string>(StringComparer.Ordinal);
            for (var offset = 0; offset <= 10000; offset += limit)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, FormattableString.Invariant($"{path}?limit={limit}&offset={offset}"));
                using var response = await SendAsync(client, request, key, null, ct);
                var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
                var voices = Property(root, "voices");
                if (voices.ValueKind != JsonValueKind.Array) throw new JsonException("Giggy returned an invalid voice list.");
                var added = false;
                foreach (var item in Array(voices))
                {
                    if (Uuid(String(item, "voice_id")) is not { } voice) continue;
                    added |= pageIds.Add(voice);
                    if (!seen.Add(voice)) continue;
                    yield return Describe(Speech + "/" + voice, String(item, "name") ?? voice, "speech", ["realtime", "voice"]);
                }
                if (voices.GetArrayLength() < limit || !added && offset != 0) break;
            }
        }
    }

    private static Model Describe(string id, string name, string type, string[] tags)
        => new() { Id = id, Name = name, OwnedBy = "Giggy", Type = type, Tags = tags };

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var settings = ReadScoped(Id, request.SessionConfig?.ProviderOptions, NoFields);
        var scope = model == Transcription ? "stt" : IsSpeechModel(model) ? "tts" : throw new ProviderRequestException("Unknown Giggy realtime model.");
        var voice = ModelVoice(model);
        if (settings.Remove("voice_id", out var option))
        {
            var specified = option.ValueKind == JsonValueKind.String ? Uuid(option.GetString()) : null;
            if (scope != "tts" || specified is null || voice is not null && specified != voice)
                throw new ProviderRequestException("Invalid Giggy realtime voice.");
            voice = specified;
        }
        if (scope == "tts" && voice is null) throw new ProviderRequestException("Giggy realtime speech requires a voice UUID.");
        var ttl = 60;
        if (settings.Remove("ttl_seconds", out var duration) && (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt32(out ttl) || ttl is < 60 or > 900))
            throw new ProviderRequestException("Giggy ttl_seconds must be an integer from 60 to 900.");
        if (settings.Count != 0) throw new ProviderRequestException("Unrecognized Giggy token options.");
        var key = Key();
        using var client = clients.CreateClient(Id);
        using var upstream = NativeHttp.Post("realtime/client-secrets", new { ttl_seconds = ttl, scopes = new[] { scope } }, _ => { }, headers, Json, "application/json");
        using var result = await SendAsync(client, upstream, key, null, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(result, Json, ct);
        var token = RealtimeOptions.Required(raw, "client_secret", key);
        var expiry = RealtimeOptions.ReadDate(String(raw, "expires_at"));
        var now = DateTimeOffset.UtcNow;
        if (token.Length is < 1 or > 4096 || token.StartsWith("giggy_sk_", StringComparison.Ordinal) || !token.All(ProtocolCharacter)
            || expiry is null || expiry <= now || expiry > now.AddSeconds(ttl + 5)
            || !Array(Property(raw, "scopes")).Select(value => value.ValueKind == JsonValueKind.String ? value.GetString() : null).SequenceEqual([scope]))
            throw new JsonException("Giggy returned an invalid realtime credential.");
        return new() { Token = token, ExpiresAt = expiry.Value.ToUnixTimeSeconds(),
            Url = scope == "stt" ? Socket + "audio/transcriptions" : Socket + "text-to-speech/" + voice + "/stream-input" };
    }

    private static bool ProtocolCharacter(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, string key,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct, params HttpStatusCode[] additionalStatuses)
    {
        if (headers is not null) NativeHttp.ApplyHeaders(request, headers);
        request.Headers.Remove("xi-api-key");
        request.Headers.Add("xi-api-key", key);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode || additionalStatuses.Contains(response.StatusCode)) return response;
        using (response)
        {
            await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct,
                body => String(Property(body, "detail"), "message") ?? String(Property(body, "error"), "message"));
            throw new HttpRequestException("Unexpected Giggy response.");
        }
    }

    private static JsonElement Generation(JsonElement root) => Property(root, "generation") is { ValueKind: JsonValueKind.Object } nested ? nested : root;
    private static long? Count(JsonElement root, string field)
        => Property(root, field) is { ValueKind: JsonValueKind.Number } entry && entry.TryGetInt64(out var number) && number >= 0 ? number : null;

    private static async Task<JsonElement> WaitAsync(HttpClient client, HttpResponseMessage admission, string key, CancellationToken ct)
    {
        var generation = Generation(await NativeHttp.ReadAsync<JsonElement>(admission, Json, ct));
        var id = Uuid(String(generation, "generation_uuid")) ?? throw new JsonException("Giggy returned no generation UUID.");
        var pause = PollDelay(admission);
        while (true)
        {
            var status = String(generation, "status");
            switch (status)
            {
                case "completed": return generation;
                case "cancelled": case "failed": case "admission_failed":
                    throw new ProviderRequestException($"Giggy generation {id} did not complete.", 502);
                case null: case "queued": case "processing": break;
                default: throw new JsonException("Giggy returned an unknown generation status.");
            }
            await Task.Delay(pause, ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, "generations/" + id);
            using var response = await SendAsync(client, request, key, null, ct, HttpStatusCode.TooManyRequests);
            pause = PollDelay(response);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) continue;
            generation = Generation(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct));
            if (Uuid(String(generation, "generation_uuid")) != id || String(generation, "status") is null)
                throw new JsonException("Giggy returned invalid generation state.");
        }
    }

    private static TimeSpan PollDelay(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        var duration = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
        return duration is { TotalSeconds: >= 0 and <= 3600 } ? duration.Value : TimeSpan.FromSeconds(2);
    }

    private static string ResultUrl(JsonElement generation)
        => String(Property(generation, "result"), "url") ?? throw new ProviderRequestException("Giggy generation audio or transcript has expired.", 410);

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static long? HeaderCount(HttpResponseMessage response, string name)
        => long.TryParse(Header(response, name), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;
}
