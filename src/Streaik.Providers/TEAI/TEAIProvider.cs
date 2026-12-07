using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.TEAI;

public static class TEAIRegistration
{
    public static IServiceCollection AddTEAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "teai", "https://api.teai.io/v1/");
        return services.AddProvider<TEAIProvider>("teai");
    }
}

internal sealed class TEAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, "teai"), INativeChatOptionsProvider;
