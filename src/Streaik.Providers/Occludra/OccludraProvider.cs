using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Occludra;

public static class OccludraProviderRegistration
{
    public static IServiceCollection AddOccludra(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, OccludraProvider.Id, "https://api.aisecuritygateway.ai/v1/");
        PublicMediaDelivery.AddClient(services, OccludraProvider.Assets);
        return services.AddProvider<OccludraProvider>(OccludraProvider.Id);
    }
}

internal sealed class OccludraProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "occludra", Assets = "occludra-assets";

    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override int? ReadMaxTokens(JsonElement model)
        => Property(model, "max_output_tokens") is { ValueKind: JsonValueKind.Number } limit && limit.TryGetInt32(out var tokens)
            ? tokens : base.ReadMaxTokens(model);

    protected override string ReadModelType(JsonElement model)
        => String(model, "type")?.ToLowerInvariant() is "image" or "image_generation" or "image-generation" or "text-to-image"
            || Array(Property(model, "output_modalities")).Any(output => output.ValueKind == JsonValueKind.String && output.ValueEquals("image"))
            ? "image" : "language";

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        => await cache.GetOrCreateAsync((Id, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))), async entry =>
        {
            var catalog = await base.FetchModelsAsync(key, ct);
            if (catalog.ValueKind != JsonValueKind.Array && Property(catalog, "data").ValueKind != JsonValueKind.Array)
                throw new JsonException("Occludra returned no model catalog.");
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            return catalog;
        });

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await foreach (var entry in ListModelsAsync(lookup.Token))
                if (entry.Id == model && entry.Type == "image") return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // Catalog discovery is best-effort; do not make chat depend on it.
        }
        return false;
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, ApiKey(), request, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Occludra supports image generation, not image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Occludra supports image generation, not image editing.", 422);
}
