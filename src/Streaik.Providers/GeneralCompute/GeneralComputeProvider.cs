using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.GeneralCompute;

public static class GeneralComputeProviderRegistration
{
    public static IServiceCollection AddGeneralCompute(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GeneralComputeProvider.Id, "https://api.generalcompute.com/v1/");
        return services.AddProvider<GeneralComputeProvider>(GeneralComputeProvider.Id);
    }
}

internal sealed class GeneralComputeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "generalcompute";
    protected override bool HasPublicCatalog => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "public/models", static _ => { }, ct);
    }
}
