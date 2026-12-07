using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class ClankieProviderRegistration
{
    public static IServiceCollection AddClankie(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ClankieProvider.Id, "https://api.clankie.ai/api/v1/");
        return services.AddProvider<ClankieProvider>(ClankieProvider.Id);
    }
}

internal sealed class ClankieProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, INativeChatOptionsProvider, IModelListingProvider
{
    internal const string Id = "clankie";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id);

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);
}
