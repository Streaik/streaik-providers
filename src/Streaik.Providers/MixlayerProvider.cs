using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class MixlayerProviderRegistration
{
    public static IServiceCollection AddMixlayer(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MixlayerProvider.Id, "https://models.mixlayer.ai/v1/");
        return services.AddProvider<MixlayerProvider>(MixlayerProvider.Id);
    }
}

internal sealed class MixlayerProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "mixlayer";
    protected override bool AcceptChatOptionEnvelopes => true;
}
