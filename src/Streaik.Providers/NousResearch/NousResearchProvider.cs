using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.NousResearch;

public static class NousResearchRegistration
{
    public static IServiceCollection AddNousResearch(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NousResearchProvider.Id, "https://inference-api.nousresearch.com/v1/");
        return services.AddProvider<NousResearchProvider>(NousResearchProvider.Id);
    }
}

internal sealed class NousResearchProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "nousresearch";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);
}
