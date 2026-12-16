using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.Finora;

public static class FinoraRegistration
{
    public static IServiceCollection AddFinora(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FinoraProvider.Id, "https://finorahq.org/api/v1/");
        return services.AddProvider<FinoraProvider>(FinoraProvider.Id);
    }
}

internal sealed class FinoraProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "finora";
    protected override bool AcceptChatOptionEnvelopes => true;
}
