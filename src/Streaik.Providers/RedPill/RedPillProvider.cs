using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.RedPill;

public static class RedPillProviderRegistration
{
    public static IServiceCollection AddRedPill(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RedPillProvider.Id, "https://api.redpill.ai/v1/");
        PublicMediaDelivery.AddClient(services, RedPillProvider.Assets);
        return services.AddProvider<RedPillProvider>(RedPillProvider.Id);
    }
}

internal sealed class RedPillProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "redpill", Assets = "redpill-assets";
    // The language catalog does not enumerate these image-generation endpoints.
    private static readonly string[] ImageModels =
    [
        "stability/stable-diffusion-3-5-large", "stability/stable-diffusion-3-5-medium", "stability/stable-diffusion-ultra",
        "recraft/recraft-v3", "recraft/recraft-v3-svg", "segmind/sd3-turbo"
    ];

    protected override bool AcceptChatOptionEnvelopes => true;

    protected override ModelPricing? Pricing(JsonElement model)
        => ProviderPrices.ReadPair(Property(model, "pricing"), "prompt", "completion");

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            if (ImageModels.Contains(model.Id, StringComparer.Ordinal)) model.Type = "image";
            yield return model;
        }
        foreach (var id in ImageModels)
            if (seen.Add(id)) yield return new() { Id = id, Name = id[(id.IndexOf('/') + 1)..], OwnedBy = "RedPill", Type = "image" };
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(ImageModels.Contains(model, StringComparer.Ordinal));

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var assets = CreateClient(Assets);
        request.N ??= 1;
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, assets, Id, ApiKey(), request, headers, ct,
            request.Model == "recraft/recraft-v3-svg" ? "svg" : "png");
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("RedPill supports text-to-image generation only.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("RedPill supports text-to-image generation only.", 422);
}
