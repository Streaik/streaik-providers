using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.FrontiereAI;

public static class FrontiereAIRegistration
{
    public static IServiceCollection AddFrontiereAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FrontiereAIProvider.Id, "https://getfrontiereai.eu/api/v1/");
        PublicMediaDelivery.AddClient(services, FrontiereAIProvider.DeliveryClient);
        services.AddMemoryCache();
        return services.AddProvider<FrontiereAIProvider>(FrontiereAIProvider.Id);
    }
}

internal sealed partial class FrontiereAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "frontiereai";
    internal const string DeliveryClient = Id + "-media-delivery";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var item in await ReadCatalogAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            yield return Describe(item);
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        try
        {
            var item = (await ReadCatalogAsync(ct)).FirstOrDefault(item => NativeId(String(item, "id")!) == model);
            if (item.ValueKind == JsonValueKind.Object) return ModelType(item, model) == "image";
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or JsonException or OperationCanceledException)
        {
            // An unavailable public catalog must not take down inference for known model IDs.
        }
        return ModelType(default, model) == "image";
    }

    private async Task<JsonElement[]> ReadCatalogAsync(CancellationToken ct)
        => (await cache.GetOrCreateAsync(typeof(FrontiereAIProvider), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(4);
            using var client = CreateClient();
            // This endpoint is public. Never resolve or forward the inference credential.
            var body = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
            if (Property(body, "data") is not { ValueKind: JsonValueKind.Array } items)
                throw new JsonException("Expected a FrontiereAI models data array.");
            return items.EnumerateArray().Where(item => String(item, "id") is { } id && !string.IsNullOrWhiteSpace(NativeId(id)))
                .DistinctBy(item => NativeId(String(item, "id")!)).ToArray();
        }))!;

    private static Model Describe(JsonElement item)
    {
        var id = NativeId(String(item, "id")!);
        return new()
        {
            Id = id, Name = String(item, "name") ?? id, OwnedBy = String(item, "owned_by") ?? "FrontiereAI",
            Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item), Type = ModelType(item, id)
        };
    }

    private static string NativeId(string id) => id.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase) ? id[(Id.Length + 1)..] : id;

    private static string ModelType(JsonElement item, string model)
        => (item.ValueKind == JsonValueKind.Object ? String(item, "type")?.ToLowerInvariant() : null) switch
        {
            "embedding" or "embeddings" => "embedding",
            "image" => "image",
            "chat" or "language" => "language",
            _ when model.Contains("embed", StringComparison.OrdinalIgnoreCase) => "embedding",
            _ when model.Contains("flux", StringComparison.OrdinalIgnoreCase) || model.Contains("stable-diffusion", StringComparison.OrdinalIgnoreCase)
                || model.Contains("-image", StringComparison.OrdinalIgnoreCase) => "image",
            _ => "language"
        };

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());
}
