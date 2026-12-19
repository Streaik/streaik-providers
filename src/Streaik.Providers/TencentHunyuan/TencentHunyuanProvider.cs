using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.TencentHunyuan;

public static class TencentHunyuanRegistration
{
    public static IServiceCollection AddTencentHunyuan(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TencentHunyuanProvider.Id, "https://api.hunyuan.cloud.tencent.com/v1/");
        return services.AddProvider<TencentHunyuanProvider>(TencentHunyuanProvider.Id);
    }
}

internal sealed class TencentHunyuanProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "tencenthunyuan";
    protected override bool AcceptChatOptionEnvelopes => true;
}
