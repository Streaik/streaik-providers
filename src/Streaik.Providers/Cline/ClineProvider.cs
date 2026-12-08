using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class ClineProviderRegistration
{
    public static IServiceCollection AddCline(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ClineProvider.Id, "https://api.cline.bot/api/v1/");
        return services.AddProvider<ClineProvider>(ClineProvider.Id);
    }
}

internal sealed class ClineProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, ClineProvider.Id), INativeChatOptionsProvider
{
    internal const string Id = "cline";

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);
}
