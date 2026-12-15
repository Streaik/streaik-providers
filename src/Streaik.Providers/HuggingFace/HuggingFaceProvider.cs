using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class HuggingFaceProviderRegistration
{
    public static IServiceCollection AddHuggingFace(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HuggingFaceProvider.Id, "https://router.huggingface.co/");
        return services.AddProvider<HuggingFaceProvider>(HuggingFaceProvider.Id);
    }
}

internal sealed class HuggingFaceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/")
{
    internal const string Id = "huggingface";
}
