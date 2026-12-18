using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LumenfallRegistration
{
    public static IServiceCollection AddLumenfall(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LumenfallProvider.Id, "https://api.lumenfall.ai/openai/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, LumenfallProvider.LanguageCatalog, "https://openrouter.ai/api/v1/");
        PublicMediaDelivery.AddClient(services, LumenfallProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<LumenfallProvider>(LumenfallProvider.Id);
    }
}

internal sealed partial class LumenfallProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "lumenfall";
    internal const string LanguageCatalog = Id + "-language-catalog";
    internal const string Assets = Id + "-assets";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var catalog = CreateClient(LanguageCatalog);
        var languageTask = NativeHttp.GetAsync<JsonElement>(catalog, "models?output_modalities=all", _ => { }, ct);
        var mediaTask = MediaModelsAsync(ct);
        await Task.WhenAll(languageTask, mediaTask);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in await mediaTask)
            if (String(item, "id") is { Length: > 0 } id && MediaType(item) is { } type && seen.Add(id))
                yield return new() { Id = id, Name = String(item, "name") ?? id, Type = type,
                    OwnedBy = String(item, "owned_by") ?? String(item, "creator_organization") ?? Id,
                    Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item) };

        foreach (var item in Array(Property(await languageTask, "data")))
            if (String(item, "id") is { Length: > 0 } id && Property(item, "active").ValueKind != JsonValueKind.False
                && Strings(Property(item, "architecture"), "output_modalities").Contains("text", StringComparer.OrdinalIgnoreCase) && seen.Add(id))
                yield return new() { Id = id, Name = String(item, "name") ?? id, Type = "language", OwnedBy = id.Split('/')[0].TrimStart('~'),
                    Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item), ContextWindow = Integer(item, "context_length"),
                    MaxTokens = Integer(Property(item, "top_provider"), "max_completion_tokens"), Pricing = LanguagePricing(item) };
    }

    // A chat turn only needs the provider's media modalities, not the public language catalog.
    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
        => (await MediaModelsAsync(ct)).Where(item => String(item, "id") == model).Select(MediaType).FirstOrDefault(type => type is not null);

    private async Task<JsonElement[]> MediaModelsAsync(CancellationToken ct)
    {
        var key = ApiKey();
        var cacheKey = (Id, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        return (await cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            var result = await FetchModelsAsync(key, ct);
            return Array(Property(result, "data")).Where(item => Property(item, "active").ValueKind != JsonValueKind.False).ToArray();
        }))!;
    }

    private static string? MediaType(JsonElement item)
    {
        var modes = Strings(item, "modes").ToArray();
        var tags = Strings(item, "tags").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (String(item, "type") == "video" || modes.Any(mode => mode.Contains("video", StringComparison.OrdinalIgnoreCase)) || tags.Contains("video-generation"))
            return "video";
        return String(item, "type") == "image" || modes.Any(mode => mode.Contains("image", StringComparison.OrdinalIgnoreCase) || mode.Contains("vector", StringComparison.OrdinalIgnoreCase))
            || tags.Overlaps(["image-generation", "image-editing", "image-upscaling"]) ? "image" : null;
    }

    private static IEnumerable<string> Strings(JsonElement item, string name)
        => Array(Property(item, name)).Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!);

    private static int? Integer(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static ModelPricing? LanguagePricing(JsonElement item)
    {
        var pricing = Property(item, "pricing");
        var input = ProviderPrices.TokenPrice(Property(pricing, "prompt"));
        var output = ProviderPrices.TokenPrice(Property(pricing, "completion"));
        return input is null && output is null ? null : new() { Input = input ?? 0, Output = output ?? 0 };
    }
}
