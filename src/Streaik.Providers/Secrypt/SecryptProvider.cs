using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.Secrypt;

public static class SecryptProviderRegistration
{
    public static IServiceCollection AddSecrypt(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SecryptProvider.Id, "https://secrypt.space/v1/");
        return services.AddProvider<SecryptProvider>(SecryptProvider.Id);
    }
}

internal sealed class SecryptProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "secrypt";
    protected override bool HasPublicCatalog => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
    }
}
