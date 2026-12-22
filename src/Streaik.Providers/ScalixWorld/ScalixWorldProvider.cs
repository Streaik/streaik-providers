using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers.ScalixWorld;

public static class ScalixWorldProviderRegistration
{
    public static IServiceCollection AddScalixWorld(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ScalixWorldProvider.Id, "https://api.scalix.world/v1/ai/");
        return services.AddProvider<ScalixWorldProvider>(ScalixWorldProvider.Id);
    }
}

internal sealed class ScalixWorldProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "scalixworld";
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";
    protected override int? ReadMaxTokens(JsonElement model)
        => ProviderModelJson.ReadInt32(model, "max_output_tokens") ?? base.ReadMaxTokens(model);
}
