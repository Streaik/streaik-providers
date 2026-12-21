using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.Poolside;

public static class PoolsideProviderRegistration
{
    public static IServiceCollection AddPoolside(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PoolsideProvider.Id, "https://inference.poolside.ai/v1/");
        return services.AddProvider<PoolsideProvider>(PoolsideProvider.Id);
    }
}

internal sealed class PoolsideProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "poolside";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";
    protected override int? ReadMaxTokens(JsonElement model)
        => ProviderModelJson.ReadInt32(model, "max_completion_tokens") ?? base.ReadMaxTokens(model);
}
