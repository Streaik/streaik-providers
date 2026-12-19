using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.ReByteModels;

public static class ReByteModelsProviderRegistration
{
    public static IServiceCollection AddReByteModels(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ReByteModelsProvider.Id, "https://model.rebyte.ai/v1/");
        return services.AddProvider<ReByteModelsProvider>(ReByteModelsProvider.Id);
    }
}

internal sealed class ReByteModelsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "rebytemodels";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);
}
