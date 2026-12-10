using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class MorphProviderRegistration
{
    public static IServiceCollection AddMorph(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "morph", "https://api.morphllm.com/v1/");
        return services.AddProvider<MorphProvider>("morph");
    }
}

internal sealed class MorphProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, "morph"), INativeChatOptionsProvider;
