using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class ChainHubProviderRegistration
{
    public static IServiceCollection AddChainHub(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "chainhub", "https://api.chainhub.tech/v1/");
        return services.AddProvider<ChainHubProvider>("chainhub", "anthropic-version", "anthropic-beta");
    }
}

internal sealed class ChainHubProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, "chainhub", "messages")
{
    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type == "model") model.Type = "language";
            yield return model;
        }
    }
}
