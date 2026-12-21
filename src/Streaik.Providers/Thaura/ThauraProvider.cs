using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Thaura;

public static class ThauraRegistration
{
    public static IServiceCollection AddThaura(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ThauraProvider.Id, "https://backend.thaura.ai/v1/");
        return services.AddProvider<ThauraProvider>(ThauraProvider.Id);
    }
}

internal sealed class ThauraProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "thaura";

    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);
}
