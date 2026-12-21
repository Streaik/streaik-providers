using Microsoft.Extensions.DependencyInjection;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class UniAPIRegistration
{
    public static IServiceCollection AddUniAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, UniAPIProvider.Id, "https://api.uniapi.io/v1/");
        return services.AddProvider<UniAPIProvider>(UniAPIProvider.Id);
    }
}

internal sealed class UniAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "uniapi";
    private readonly BearerTextEndpoints responses = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => responses.StreamResponseAsync(request, headers, ct);
}
