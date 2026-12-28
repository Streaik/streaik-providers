using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.Nodebyt;

public static class NodebytRegistration
{
    public static IServiceCollection AddNodebyt(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NodebytProvider.Id, "https://api.nodebyt.com/v1/");
        return services.AddProvider<NodebytProvider>(NodebytProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class NodebytProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true), INativeChatOptionsProvider
{
    internal const string Id = "nodebyt";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
}
