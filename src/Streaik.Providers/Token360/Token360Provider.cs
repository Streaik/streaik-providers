using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class Token360Registration
{
    public static IServiceCollection AddToken360(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, Token360Provider.Id, "https://api.token360.ai/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, Token360Provider.Catalog, "https://www.token360.ai/");
        PublicMediaDelivery.AddClient(services, Token360Provider.Assets);
        return services.AddProvider<Token360Provider>(Token360Provider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class Token360Provider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true), IImageModelRoutingProvider
{
    internal const string Id = "token360", Catalog = "token360-catalog", Assets = "token360-assets";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    private async Task<JsonElement> CatalogAsync(CancellationToken ct)
        => await cache.GetOrCreateAsync(Catalog, async entry =>
        {
            using var client = CreateClient(Catalog);
            var raw = await NativeHttp.GetAsync<JsonElement>(client, "api/backend/public/models?size=2000", _ => { }, ct);
            var items = raw.ValueKind == JsonValueKind.Array ? raw : Property(Property(raw, "data"), "list");
            if (items.ValueKind != JsonValueKind.Array) throw new JsonException("Token360 returned no model catalog.");
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);
            return items;
        });

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<(string, string)>();
        foreach (var item in Array(await CatalogAsync(ct)))
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "name") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var publisher = Property(item, "publisher");
            foreach (var type in ModelTypes(item))
            {
                if (!seen.Add((id, type))) continue;
                yield return new()
                {
                    Id = id, Type = type, Name = String(item, "displayName") ?? id,
                    OwnedBy = String(publisher, "displayName") ?? String(publisher, "displayNameEn") ?? String(publisher, "name") ?? Id,
                    Description = String(item, "descriptionEn") ?? String(item, "description") ?? String(item, "descriptionZh"),
                    ContextWindow = ContextLength(item),
                    Pricing = type == "language" ? ProviderPrices.ReadPair(Property(item, "displayPricing"), "inputPrice", "outputPrice") : null
                };
            }
        }
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) return null;
        try
        {
            var types = Array(await CatalogAsync(ct)).Where(item => String(item, "name") == model
                && Property(item, "active").ValueKind != JsonValueKind.False).SelectMany(ModelTypes).Distinct().ToArray();
            return types.Contains("language") ? "language" : types.Length == 1 ? types[0] : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            // Catalog discovery is best effort; explicitly selected chat models can still be sent upstream.
            return null;
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => await ResolveModelTypeAsync(model, ct) == "image";

    private static IEnumerable<string> ModelTypes(JsonElement item)
    {
        var type = String(item, "modelType")?.Trim().ToUpperInvariant();
        var primary = type switch
        {
            "TEXT_GENERATION" or "CHAT" or "LLM" or "LANGUAGE" => "language",
            "IMAGE_GENERATION" => "image",
            "VIDEO_GENERATION" => "video",
            "TRANSCRIPTION" or "SPEECH_TO_TEXT" => "transcription",
            "TEXT_TO_SPEECH" or "AUDIO_GENERATION" => "speech",
            _ => null
        };
        if (type is "EMBEDDING" or "TEXT_EMBEDDING" or "RERANK" or "RERANKING") yield break;
        if (primary is not null) yield return primary;
        var outputs = Array(Property(item, "modelOutputTypes")).ToArray();
        foreach (var output in outputs)
        {
            var additional = (output.ValueKind == JsonValueKind.String ? output.GetString()?.Trim().ToLowerInvariant() : null) switch
            {
                "text" when primary is null => "language",
                "image" => "image", "video" => "video", "audio" => "speech", _ => null
            };
            if (additional is not null && additional != primary) yield return additional;
        }
        if (type is null && outputs.Length == 0) yield return "language";
    }

    private static int? ContextLength(JsonElement item)
    {
        foreach (var name in new[] { "context_length", "contextWindow", "context_window", "max_context_length", "maxContextLength" })
            if (int.TryParse(Property(item, name).ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var length) && length > 0)
                return length;
        return null;
    }
}
