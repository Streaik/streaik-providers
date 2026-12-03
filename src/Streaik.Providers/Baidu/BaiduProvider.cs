using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class BaiduProviderRegistration
{
    public static IServiceCollection AddBaidu(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BaiduProvider.Id, "https://aistudio.baidu.com/llm/lmapi/v3/");
        return services.AddProvider<BaiduProvider>(BaiduProvider.Id);
    }
}

// The upstream speaks Chat Completions. Other text protocols use the gateway's existing bridges.
internal sealed class BaiduProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    public const string Id = "baidu";
}
