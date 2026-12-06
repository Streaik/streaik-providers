using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ModelScope;

public static class ModelScopeProviderRegistration
{
    public static IServiceCollection AddModelScope(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ModelScopeProvider.Id, "https://api-inference.modelscope.ai/v1/");
        PublicMediaDelivery.AddClient(services, ModelScopeProvider.Assets);
        return services.AddProvider<ModelScopeProvider>(ModelScopeProvider.Id);
    }
}

internal sealed partial class ModelScopeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "modelscope";
    internal const string Assets = Id + "-assets";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var result = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(result, "data")))
        {
            if (String(item, "id") is not { } id || string.IsNullOrWhiteSpace(id)) continue;
            var name = String(item, "name");
            yield return new() { Id = id, Name = string.IsNullOrWhiteSpace(name) ? id : name,
                OwnedBy = String(item, "owned_by") ?? Id, Type = IsImage(item) ? "image" : "language",
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item) };
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        await foreach (var item in ListModelsAsync(ct))
            if (item.Id == model) return item.Type == "image";
        return false;
    }

    private static bool IsImage(JsonElement item)
        => new[] { "type", "task", "tasks", "capabilities", "output_modalities" }.Any(name => ImageTask(Property(item, name)));

    private static bool ImageTask(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()?.ToLowerInvariant() is "image" or "image_generation" or "image-generation"
            or "text_to_image" or "text-to-image" or "image_to_image" or "image-to-image",
        JsonValueKind.Array => value.EnumerateArray().Any(ImageTask),
        _ => false
    };
}
