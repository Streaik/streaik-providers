using Microsoft.Extensions.DependencyInjection;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class OptidataProviderRegistration
{
    public static IServiceCollection AddOptidata(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OptidataProvider.Id, "https://inference.evoke.opd.run/v1/");
        return services.AddProvider<OptidataProvider>(OptidataProvider.Id);
    }
}

internal sealed class OptidataProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider
{
    internal const string Id = "optidata";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
}
