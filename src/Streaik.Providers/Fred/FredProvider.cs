using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class FredRegistration
{
    public static IServiceCollection AddFred(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FredProvider.Id, "https://api.fredcode.net/v1/");
        return services.AddProvider<FredProvider>(FredProvider.Id);
    }
}

internal sealed class FredProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "fred";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);
}
