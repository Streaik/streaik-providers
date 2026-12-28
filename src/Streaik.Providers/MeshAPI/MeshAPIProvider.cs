using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.MeshAPI;

public static class MeshAPIProviderRegistration
{
    public static IServiceCollection AddMeshAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MeshAPIProvider.Id, "https://api.meshapi.ai/v1/");
        return services.AddProvider<MeshAPIProvider>(MeshAPIProvider.Id);
    }
}

internal sealed class MeshAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "meshapi";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    private readonly BearerTextEndpoints responses = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var root = await FetchModelsAsync(key, ct);
        foreach (var item in Array(root.ValueKind == JsonValueKind.Array ? root : Property(root, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            yield return new() { Id = id, Name = String(item, "name") ?? id, Type = "language",
                OwnedBy = String(item, "brand") ?? String(item, "owned_by") ?? Id, ContextWindow = ReadContextWindow(item),
                MaxTokens = ReadMaxTokens(item), Description = ReadModelDescription(item), Created = ProviderModelJson.ReadCreated(item) };
        }
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => responses.StreamResponseAsync(request, headers, ct);
}
