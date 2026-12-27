using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Nodion;

public static class NodionProviderRegistration
{
    public static IServiceCollection AddNodion(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, NodionProvider.Id, "https://api.nodion.ai/v1/");
        return services.AddProvider<NodionProvider>(NodionProvider.Id);
    }
}

internal sealed partial class NodionProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleGatewayAudio(clients, credentials, Id, transcriptErrorCode: ErrorCode),
      IResponsesProvider, IRerankingProvider, IDecisionsProvider, IImageModelRoutingProvider
{
    internal const string Id = "nodion";

    private readonly BearerTextEndpoints text = new(clients, credentials, Id, providerOptionsEnvelope: true,
        legacyMetadata: true, errorCode: ErrorCode);
    private readonly NodionDecisions decisions = new(clients, credentials);
    private readonly IMemoryCache modelCache = cache;

    protected override Func<JsonElement, string?> NativeErrorCode => ErrorCode;

    private static string? ErrorCode(JsonElement body) => String(Property(body, "error"), "code");
}
