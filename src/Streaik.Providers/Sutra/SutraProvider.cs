using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Sutra;

public static class SutraRegistration
{
    public static IServiceCollection AddSutra(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SutraProvider.Id, "https://api.two.ai/v2/");
        return services.AddProvider<SutraProvider>(SutraProvider.Id);
    }
}

internal sealed class SutraProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "sutra";

    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);
}
