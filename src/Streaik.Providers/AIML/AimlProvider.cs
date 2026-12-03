using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class AIMLRegistration
{
    public static IServiceCollection AddAIML(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "aiml", "https://api.aimlapi.com/");
        PublicMediaDelivery.AddClient(services, AimlProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<AimlProvider>("aiml");
    }
}

internal sealed partial class AimlProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, "aiml", "v1/"), IImageModelRoutingProvider, ISpeechProvider, ITranscriptionProvider, IVideoProvider
{
    private const string Id = "aiml";
    internal const string Assets = "aiml-assets";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var entry in await CatalogAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            var id = String(entry, "id");
            var type = ModelType(entry);
            if (string.IsNullOrWhiteSpace(id) || type is "document" or "language-completion") continue;
            var info = Property(entry, "info");
            yield return new Model { Id = id, Type = type, Name = String(info, "name") ?? id,
                OwnedBy = String(info, "developer") ?? Id, Description = String(info, "description") ?? String(entry, "description"),
                ContextWindow = Property(info, "contextLength") is { ValueKind: JsonValueKind.Number } context && context.TryGetInt32(out var length) ? length : null };
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        await foreach (var entry in ListModelsAsync(ct))
            if (entry.Id == model) return entry.Type == "image";
        return false;
    }

    private async Task<JsonElement[]> CatalogAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return (await cache.GetOrCreateAsync("aiml-public-model-catalog", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            using var client = CreateClient();
            // AIML exposes its catalog at /models, not /v1/models, without authentication.
            var result = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
            var data = result.ValueKind == JsonValueKind.Array ? result : Property(result, "data");
            if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Missing AIML model catalog.");
            return Array(data).ToArray();
        }))!;
    }

    private static string ModelType(JsonElement entry)
        => (String(entry, "type") ?? "model") switch
        {
            var t when t.Contains("responses") || t.Contains("chat-completions") || t.Contains("anthropic") || t.Contains("optical-character-recognition") => "language",
            var t when t.Contains("text-to-speech") || t.Contains("audio-generations") => "speech",
            var t when t.Contains("speech-to-text") => "transcription",
            var t when t.Contains("embeddings") => "embedding",
            var t when t.Contains("video-generations") => "video",
            var t when t.Contains("image-") => "image",
            var t => t
        };

    private static Dictionary<string, JsonElement> Native(IReadOnlyDictionary<string, JsonElement>? fields, params string[] reserved)
        => Read(Id, fields, reserved.ToHashSet(StringComparer.OrdinalIgnoreCase));

    private static void WhenSet<T>(Dictionary<string, JsonElement> body, string name, T value)
    {
        if (value is not null) Set(body, name, value);
    }

    private static JsonElement SafeBody(JsonElement raw, string key, IEnumerable<string>? urls = null)
    {
        raw = SafeResult(raw, key);
        foreach (var url in urls ?? [])
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Query.Length > 0 || uri.Fragment.Length > 0))
                raw = SafeResult(raw, key, url);
        return raw;
    }

    private static Dictionary<string, JsonElement> MediaMetadata(JsonElement raw)
    {
        // Keep all native fields and also expose the reported cost where the gateway looks for it.
        var cost = Property(Property(Property(raw, "meta"), "usage"), "usd_spent");
        if (cost.ValueKind != JsonValueKind.Number || !cost.TryGetDecimal(out var usd)) return Metadata(Id, raw);
        var fields = raw.EnumerateObject().ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
        fields.TryAdd("cost", JsonSerializer.SerializeToElement(usd));
        return Metadata(Id, fields);
    }

    private async Task<(string Data, string Mime)> DownloadAsync(string url, string fallbackMime, int limit, CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        return await PublicMediaDelivery.DownloadAsync(delivery, url, fallbackMime, limit, ct);
    }
}
