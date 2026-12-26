using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ShuttleAI;

public static class ShuttleAIRegistration
{
    public static IServiceCollection AddShuttleAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ShuttleAIProvider.Id, "https://api.shuttleai.com/v1/");
        return services.AddProvider<ShuttleAIProvider>(ShuttleAIProvider.Id);
    }
}

internal sealed class ShuttleAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "shuttleai";
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => base.ReadModelType(model) ?? "language";

    // The catalog endpoint is unauthenticated, but discovering it is opt-in at the gateway.
    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
    }
}
