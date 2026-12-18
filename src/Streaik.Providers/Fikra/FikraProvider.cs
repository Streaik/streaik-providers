using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Fikra;

public static class FikraRegistration
{
    public static IServiceCollection AddFikra(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FikraProvider.Id, "https://api.fikraapi.co.ke/v1/");
        return services.AddProvider<FikraProvider>(FikraProvider.Id);
    }
}

internal sealed class FikraProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "fikra";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);
}
