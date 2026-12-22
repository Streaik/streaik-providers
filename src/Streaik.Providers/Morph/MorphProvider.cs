using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class MorphProviderRegistration
{
    public static IServiceCollection AddMorph(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MorphProvider.Id, "https://api.morphllm.com/v1/");
        return services.AddProvider<MorphProvider>(MorphProvider.Id);
    }
}

internal sealed partial class MorphProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "morph";
}
