using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Decisions;

namespace Streaik.Providers.DecisionAPI;

public static class DecisionAPIProviderRegistration
{
    public static IServiceCollection AddDecisionAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DecisionAPIProvider.Id, "https://decisionapi.org/");
        return services.AddProvider<DecisionAPIProvider>(DecisionAPIProvider.Id, "Idempotency-Key");
    }
}

internal sealed class DecisionAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : SystemOneDecisionProvider(clients, credentials, Id)
{
    internal const string Id = "decisionapi";
}
