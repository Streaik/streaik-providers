using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.Keyplex;

public static class KeyplexRegistration
{
    public static IServiceCollection AddKeyplex(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KeyplexProvider.Id, "https://keyplex.ai/api/v1/");
        return services.AddProvider<KeyplexProvider>(KeyplexProvider.Id);
    }
}

internal sealed class KeyplexProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "keyplex";
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
    }
}
