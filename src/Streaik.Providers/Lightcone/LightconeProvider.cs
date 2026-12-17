using Microsoft.Extensions.DependencyInjection;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers.Lightcone;

public static class LightconeProviderRegistration
{
    public static IServiceCollection AddLightcone(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LightconeProvider.Id, "https://api.tzafon.ai/v1/");
        return services.AddProvider<LightconeProvider>(LightconeProvider.Id);
    }
}

internal sealed class LightconeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "lightcone";
    protected override bool AcceptChatOptionEnvelopes => true;

    private readonly BearerTextEndpoints responses = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => responses.StreamResponseAsync(request, headers, ct);
}
