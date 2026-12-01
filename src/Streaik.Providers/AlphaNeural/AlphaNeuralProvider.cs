using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AlphaNeuralRegistration
{
    public static IServiceCollection AddAlphaNeural(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AlphaNeuralProvider.Id, "https://proxy.alfnrl.io/v1/");
        PublicMediaDelivery.AddClient(services, AlphaNeuralProvider.Assets);
        return services.AddProvider<AlphaNeuralProvider>(AlphaNeuralProvider.Id);
    }
}

internal sealed partial class AlphaNeuralProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "alphaneural";
    internal const string Assets = "alphaneural-assets";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var body = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(body, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model) continue;
            var image = IsImageModel(model) || Property(Property(item, "capabilities"), "image").ValueKind == JsonValueKind.True
                || new[] { "type", "modalities", "capability", "capabilities" }.Any(name => IsImageModel(String(item, name) ?? ""));
            yield return new()
            {
                Id = model, Name = String(item, "name") ?? model, OwnedBy = String(item, "owned_by") ?? Id,
                Type = image ? "image" : model.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language",
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item)
            };
        }
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));

    private static bool IsImageModel(string model) => model.Contains("image", StringComparison.OrdinalIgnoreCase)
        || model.Contains("dall-e", StringComparison.OrdinalIgnoreCase) || model.Contains("dalle", StringComparison.OrdinalIgnoreCase);
}
