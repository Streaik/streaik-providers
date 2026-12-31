using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.HttpFileTranscription;

namespace Streaik.Providers;

public static class AquaVoiceRegistration
{
    public static IServiceCollection AddAquaVoice(this IServiceCollection services, bool callerOwnedKeys = false)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton(new AquaAccess(callerOwnedKeys));
        ProviderServiceCollectionExtensions.AddClient(services, AquaVoiceProvider.Id, "https://api.aquavoice.com/v1/");
        return services.AddProvider<AquaVoiceProvider>(AquaVoiceProvider.Id, "Idempotency-Key", "X-Client-Request-Id");
    }
}

internal sealed record AquaAccess(bool CallerOwnedKeys);

internal sealed partial class AquaVoiceProvider(IHttpClientFactory clients, IProviderCredentials credentials,
    AquaAccess access, IHttpContextAccessor context, IConfiguration configuration)
    : IModelListingProvider, IChatAudioRoutingProvider, ITranscriptionProvider, IRawAudioTranscriptionProvider, IRealtimeTokenProvider
{
    internal const string Id = "aquavoice";
    private const string Avalon = "avalon-2";
    private const string Dictation = "dictation";
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == Avalon;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        using var get = new HttpRequestMessage(HttpMethod.Get, "models");
        get.Headers.Authorization = new("Bearer", key);
        using var response = await client.SendAsync(get, ct);
        // A dictation-only key is not allowed to list transcription models.
        if (response.StatusCode != System.Net.HttpStatusCode.Forbidden)
        {
            response.EnsureSuccessStatusCode();
            var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (Array(Property(body, "data")).Any(m => String(m, "id") is Avalon or "avalon-v1.5"))
                yield return new() { Id = Avalon, Name = "Avalon 2", Type = "transcription", OwnedBy = "Aqua Voice" };
        }
        yield return new() { Id = Dictation, Name = "Aqua Voice Dictation", Type = "transcription", OwnedBy = "Aqua Voice", Tags = ["realtime"] };
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != Dictation) throw new ProviderRequestException("Avalon is batch-only. Choose Aqua Voice Dictation.", 400);
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var options = RealtimeOptions.Read(request, Id);
        if (options.Any(p => !access.CallerOwnedKeys || p.Key != "Aqua-User"))
            throw new ProviderRequestException("Unsupported Aqua Voice credential option.", 400);
        var member = access.CallerOwnedKeys ? options["Aqua-User"]?.ToString() : configuration["Providers:aquavoice:AquaUser"];
        if (member != null && !Regex.IsMatch(member, @"\Ausr_[0-9a-f]{32}\z")) throw new ProviderRequestException("Invalid Aqua-User.", 400);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        client.DefaultRequestHeaders.Authorization = new("Bearer", key);
        if (member != null) client.DefaultRequestHeaders.Add("Aqua-User", member);
        using var me = await client.GetAsync("me", ct);
        if (!me.IsSuccessStatusCode) throw new ProviderRequestException("Aqua Voice rejected the credential.", (int)me.StatusCode);
        var principal = await NativeHttp.ReadAsync<JsonElement>(me, Json, ct);
        var type = String(Property(principal, "credential"), "type");
        var body = new Dictionary<string, object> { ["expires_in_seconds"] = 60 };
        if (type == "app")
        {
            var user = context.HttpContext?.User;
            var identity = user?.FindFirst("oid")?.Value ?? user?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user?.FindFirst("sub")?.Value;
            if (access.CallerOwnedKeys) identity = String(Property(principal, "credential"), "id") ?? key;
            if (string.IsNullOrWhiteSpace(identity)) throw new ProviderRequestException("Aqua Voice requires an authenticated end user.", 403);
            body["end_user"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        }
        else if (type != "user") throw new JsonException("Unknown Aqua Voice key type.");
        using var response = await client.PostAsJsonAsync("auth/client-secrets", body, ct);
        if (!response.IsSuccessStatusCode) throw new ProviderRequestException("Aqua Voice rejected the dictation session.", (int)response.StatusCode);
        var lease = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var token = RealtimeOptions.Required(lease, "value", key);
        var now = DateTimeOffset.UtcNow;
        if (!Regex.IsMatch(token, @"\Aaqcs_[a-zA-Z0-9._-]{1,8192}\z") || token.Contains(key, StringComparison.Ordinal) ||
            RealtimeOptions.ReadDate(String(lease, "expires_at")) is not { } expiry || expiry <= now || expiry > now.AddSeconds(65))
            throw new JsonException("Invalid Aqua Voice credential.");
        return new() { Token = token, ExpiresAt = expiry.ToUnixTimeSeconds(), Url = "wss://api.aquavoice.com/v1/dictations/ws" };
    }

    internal static decimal? Cost(JsonElement usage) => String(usage, "type") == "duration" &&
        Property(usage, "seconds") is { ValueKind: JsonValueKind.Number } seconds && seconds.TryGetDecimal(out var duration) && duration is > 0 and <= 14400
        ? Math.Max(10m, duration) * 0.39m / 3600m : null;

    internal static Dictionary<string, string> ResponseHeaders(HttpResponseMessage response)
    {
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var (name, values) in response.Headers)
            if (name.ToLowerInvariant() is "x-request-id" or "x-should-retry" or "retry-after" || name.StartsWith("x-ratelimit-", StringComparison.OrdinalIgnoreCase))
                headers[name] = string.Join(", ", values);
        return headers;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, new HashSet<string> { "model", "file" }, legacyMetadata: true);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        var values = fields.SelectMany(pair => Values(pair.Key, pair.Value));
        using var response = await UploadAsync(model, audio, mediaType, fileName, values, headers, ct);
        if (!response.IsSuccessStatusCode) throw new ProviderRequestException("Aqua Voice transcription failed.", (int)response.StatusCode);
        var json = response.Content.Headers.ContentType?.MediaType == "application/json";
        var body = json ? await NativeHttp.ReadAsync<JsonElement>(response, Json, ct)
            : JsonSerializer.SerializeToElement(new { text = await response.Content.ReadAsStringAsync(ct) });
        body = NativeMediaOptions.SafeResult(body, RequiredKey(credentials, Id));
        var turns = Property(body, "turns");
        var items = Array(turns.ValueKind == JsonValueKind.Array ? turns : Property(body, "segments")).ToArray();
        var usage = NativeUsage(body);
        return new()
        {
            Text = String(body, "text") ?? throw new JsonException("Missing Avalon transcript."), Language = String(body, "language"),
            DurationInSeconds = Number(body, "duration") ?? Number(usage ?? default, "seconds"), Usage = usage,
            Segments = Timed(items), Words = turns.ValueKind == JsonValueKind.Array ? Timed(items.SelectMany(t => Array(Property(t, "words")))) : null,
            Warnings = Array(Property(body, "warnings")).Cast<object>().ToArray(),
            ProviderMetadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, body), Cost(usage ?? default)),
            Response = new() { Body = body, ModelId = model, Timestamp = DateTime.UtcNow, Headers = ResponseHeaders(response) }
        };
    }

    private static IEnumerable<KeyValuePair<string, string>> Values(string name, JsonElement field)
    {
        if (field.ValueKind == JsonValueKind.Null) yield break;
        if (field.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in field.EnumerateArray()) yield return new(name, item.ToString());
        }
        else yield return new(name, field.ValueKind == JsonValueKind.String ? field.GetString()! : field.GetRawText());
    }

    private static TranscriptionSegment[] Timed(IEnumerable<JsonElement> items) =>
        (from item in items let start = Number(item, "start") let end = Number(item, "end")
         where start >= 0 && end >= start && String(item, "text") != null
         select new TranscriptionSegment { Text = String(item, "text")!, StartSecond = start.Value, EndSecond = end.Value }).ToArray();
}
