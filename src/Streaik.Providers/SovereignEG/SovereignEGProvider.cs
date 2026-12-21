using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.SovereignEG;

public static class SovereignEGRegistration
{
    public static IServiceCollection AddSovereignEG(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, SovereignEGProvider.Id, "https://backend.sovereigneg.com/");
        PublicMediaDelivery.AddClient(services, SovereignEGProvider.Assets);
        return services.AddProvider<SovereignEGProvider>(SovereignEGProvider.Id);
    }
}

internal sealed partial class SovereignEGProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IImageModelRoutingProvider
{
    internal const string Id = "sovereigneg";
    internal const string Assets = Id + "-assets";

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, MediaHttp.Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, MediaHttp.Json, mediaOptions: true, legacyMetadata: true);

    protected override string? ReadModelType(JsonElement model) => String(model, "modality")?.Trim().ToLowerInvariant() switch
    {
        "chat" or "text" or "language" => "language",
        "embedding" or "embeddings" => "embedding",
        "rerank" or "reranking" => "reranking",
        "decision" or "decisions" => "decision",
        "image" => "image",
        null or "" => base.ReadModelType(model),
        _ => "other"
    };

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        => await cache.GetOrCreateAsync((Id, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))), async entry =>
        {
            var catalog = await base.FetchModelsAsync(key, ct);
            if (catalog.ValueKind != JsonValueKind.Array && Property(catalog, "data").ValueKind != JsonValueKind.Array)
                throw new JsonException("SovereignEG returned no model catalog.");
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
        if (request.Stream == true) throw new ProviderRequestException("SovereignEG does not support native image streaming.", 422);
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, ApiKey(), request, headers, ct,
            path: CompatiblePath("images/generations"));
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("SovereignEG image editing is not supported.", 422);
}
