using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class StreamLakeRegistration
{
    public static IServiceCollection AddStreamLake(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, StreamLakeProvider.Id, "https://vanchin.streamlake.ai/api/gateway/v1/endpoints/");
        return services.AddProvider<StreamLakeProvider>(StreamLakeProvider.Id);
    }
}

internal sealed class StreamLakeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "streamlake";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);
}
