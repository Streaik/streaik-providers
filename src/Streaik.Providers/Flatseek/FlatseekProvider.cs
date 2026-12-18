using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.Flatseek;

public static class FlatseekRegistration
{
    public static IServiceCollection AddFlatseek(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FlatseekProvider.Id, "https://chat.flatseek.io/v1/");
        return services.AddProvider<FlatseekProvider>(FlatseekProvider.Id);
    }
}

internal sealed class FlatseekProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "flatseek";
    protected override bool HasPublicCatalog => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override Action<HttpRequestHeaders> ChatAuth() => static _ => { };

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", ChatAuth(), ct);
    }
}
