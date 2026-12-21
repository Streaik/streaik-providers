using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class SUFYProviderRegistration
{
    public static IServiceCollection AddSUFY(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SUFYProvider.Id, "https://api.sufy.com/aitoken/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, SUFYProvider.Catalog, "https://openai.sufy.com/v1/");
        return services.AddProvider<SUFYProvider>(SUFYProvider.Id);
    }
}

internal sealed class SUFYProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "sufy", Catalog = Id + "-catalog";

    protected override bool AcceptChatOptionEnvelopes => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        // The catalog is public. Do not send the inference credential to the separate catalog host.
        using var client = CreateClient(Catalog);
        return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
    }
}
