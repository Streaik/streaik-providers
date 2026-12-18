using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class RampRouterRegistration
{
    public static IServiceCollection AddRampRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RampRouterProvider.Id, "https://api.router.com/v1/");
        return services.AddProvider<RampRouterProvider>(RampRouterProvider.Id);
    }
}

internal sealed partial class RampRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider, IDecisionsProvider
{
    internal const string Id = "ramprouter";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (IsJev(model.Id)) model.Type = "decision";
            if (model.Type == "model") model.Type = "language";
            yield return model;
        }
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
}
