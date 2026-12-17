using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class FiveDockProviderRegistration
{
    public static IServiceCollection AddFiveDock(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FiveDockProvider.Id, "https://api.5dock.com/v1/");
        return services.AddProvider<FiveDockProvider>(FiveDockProvider.Id);
    }
}

internal sealed class FiveDockProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "fivedock";
    protected override bool AcceptChatOptionEnvelopes => true;
}
