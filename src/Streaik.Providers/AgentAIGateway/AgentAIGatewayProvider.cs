using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class AgentAIGatewayProviderRegistration
{
    public static IServiceCollection AddAgentAIGateway(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AgentAIGatewayProvider.Id, "https://api.agentaigateway.com/v1/");
        return services.AddProvider<AgentAIGatewayProvider>(AgentAIGatewayProvider.Id);
    }
}

internal sealed class AgentAIGatewayProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "agentaigateway";
    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
    }
}
