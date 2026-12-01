using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class APIPodRegistration
{
    public static IServiceCollection AddAPIPod(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "apipod", "https://api.apipod.ai/v1/");
        return services.AddProvider<APIPodProvider>("apipod");
    }
}

internal sealed class APIPodProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, "apipod"), INativeChatOptionsProvider;
