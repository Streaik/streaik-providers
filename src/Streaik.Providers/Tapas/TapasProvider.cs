using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Tapas;

public static class TapasRegistration
{
    public static IServiceCollection AddTapas(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TapasProvider.Id, "https://tapas.one/v1/");
        return services.AddProvider<TapasProvider>(TapasProvider.Id);
    }
}

internal sealed class TapasProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "tapas";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);
}
