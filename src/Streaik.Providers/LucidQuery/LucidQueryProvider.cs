using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class LucidQueryRegistration
{
    public static IServiceCollection AddLucidQuery(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LucidQueryProvider.Id, "https://api.lucidquery.com/v1/");
        return services.AddProvider<LucidQueryProvider>(LucidQueryProvider.Id);
    }
}

internal sealed class LucidQueryProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "lucidquery";
    protected override bool AcceptChatOptionEnvelopes => true;
}
