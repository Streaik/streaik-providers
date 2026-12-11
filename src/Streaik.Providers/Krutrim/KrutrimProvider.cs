using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Krutrim;

public static class KrutrimRegistration
{
    public static IServiceCollection AddKrutrim(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KrutrimProvider.Id, "https://cloud.olakrutrim.com/v1/");
        return services.AddProvider<KrutrimProvider>(KrutrimProvider.Id);
    }
}

internal sealed class KrutrimProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "krutrim";

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    protected override Action<HttpRequestHeaders> ChatAuth()
    {
        var bearer = base.ChatAuth();
        return headers =>
        {
            bearer(headers);
            headers.Add("X-Krutrim-Cloud-Async", "false");
        };
    }
}
