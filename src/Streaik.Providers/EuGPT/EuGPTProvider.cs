using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class EuGPTRegistration
{
    public static IServiceCollection AddEuGPT(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EuGPTProvider.Id, "https://chat.eugpt.ai/v1/");
        return services.AddProvider<EuGPTProvider>(EuGPTProvider.Id);
    }
}

internal sealed class EuGPTProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "eugpt";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id);

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);
}
