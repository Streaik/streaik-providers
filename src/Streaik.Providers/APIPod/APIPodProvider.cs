using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class APIPodRegistration
{
    public static IServiceCollection AddAPIPod(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, APIPodProvider.Id, "https://api.apipod.ai/v1/");
        PublicMediaDelivery.AddClient(services, APIPodProvider.Assets);
        return services.AddProvider<APIPodProvider>(APIPodProvider.Id);
    }
}

internal sealed partial class APIPodProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "apipod";
    internal const string Assets = "apipod-assets";
}
