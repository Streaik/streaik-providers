using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class SargalayRegistration
{
    public static IServiceCollection AddSargalay(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SargalayProvider.Id, "https://api.sargalay.com/v1/");
        return services.AddProvider<SargalayProvider>(SargalayProvider.Id);
    }
}

internal sealed class SargalayProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "sargalay";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
}
