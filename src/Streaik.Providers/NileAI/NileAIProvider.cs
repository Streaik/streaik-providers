using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class NileAIRegistration
{
    public static IServiceCollection AddNileAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NileAIProvider.Id, "https://api.nileai.com/v1/");
        return services.AddProvider<NileAIProvider>(NileAIProvider.Id);
    }
}

internal sealed class NileAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "nileai";
}
