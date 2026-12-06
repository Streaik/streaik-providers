using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class BazaarLinkProviderRegistration
{
    public static IServiceCollection AddBazaarLink(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BazaarLinkProvider.Id, "https://bazaarlink.ai/api/v1/");
        return services.AddProvider<BazaarLinkProvider>(BazaarLinkProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class BazaarLinkProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, BazaarLinkProvider.Id, "messages")
{
    internal const string Id = "bazaarlink";
}
