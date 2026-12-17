using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class StandardComputeRegistration
{
    public static IServiceCollection AddStandardCompute(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, StandardComputeProvider.Id, "https://api.stdcmpt.com/v1/");
        return services.AddProvider<StandardComputeProvider>(StandardComputeProvider.Id);
    }
}

internal sealed class StandardComputeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "standardcompute";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        // StandardCompute's catalog is public; only inference uses the caller's key.
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        foreach (var item in Array(Property(body, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            yield return new Model
            {
                Id = id, Name = String(item, "display_name") ?? id, OwnedBy = String(item, "owned_by") ?? Id,
                Type = "language", Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Property(item, "context_length") is { ValueKind: JsonValueKind.Number } context
                    && context.TryGetInt32(out var size) ? size : null
            };
        }
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);
}
