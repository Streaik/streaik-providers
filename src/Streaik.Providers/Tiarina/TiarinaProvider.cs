using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class TiarinaRegistration
{
    public static IServiceCollection AddTiarina(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TiarinaProvider.Id, "https://api.tiarina.id/v1/");
        return services.AddProvider<TiarinaProvider>(TiarinaProvider.Id);
    }
}

internal sealed class TiarinaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "tiarina";
    protected override bool AcceptChatOptionEnvelopes => true;
}
