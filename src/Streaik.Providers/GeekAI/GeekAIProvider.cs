using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.GeekAI;

public static class GeekAIProviderRegistration
{
    public static IServiceCollection AddGeekAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GeekAIProvider.Id, "https://geekai.co/api/v1/");
        return services.AddProvider<GeekAIProvider>(GeekAIProvider.Id);
    }
}

internal sealed class GeekAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "geekai";

    protected override bool AcceptChatOptionEnvelopes => true;

    protected override int? ReadContextWindow(JsonElement model)
        => Property(model, "context") is { ValueKind: JsonValueKind.Number } context && context.TryGetInt32(out var size)
            ? size : base.ReadContextWindow(model);
}
