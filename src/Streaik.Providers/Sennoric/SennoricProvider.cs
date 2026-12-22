using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.Sennoric;

public static class SennoricRegistration
{
    public static IServiceCollection AddSennoric(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SennoricProvider.Id, "https://api.sennoric.com/v1/");
        return services.AddProvider<SennoricProvider>(SennoricProvider.Id);
    }
}

internal sealed class SennoricProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "sennoric";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        // Discovery is public upstream, but still opt-in at the gateway.
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, CompatiblePath("models"), static _ => { }, ct);
    }
}
