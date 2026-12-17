using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class NebiusProviderRegistration
{
    public static IServiceCollection AddNebius(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NebiusProvider.Id, "https://api.tokenfactory.nebius.com/v1/");
        return services.AddProvider<NebiusProvider>(NebiusProvider.Id);
    }
}

internal sealed class NebiusProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider, IEmbeddingMetadataProvider,
      IImageProvider, IRerankingProvider
{
    internal const string Id = "nebius";
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "query", "documents", "user", "service_tier" };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<ResponseRequest, ResponseResult>(client, "responses", request, Bearer(ApiKey()), headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<ResponseRequest, ResponseStreamPart>(client, "responses", request, Bearer(ApiKey()), headers,
            ResponseJson.Default, part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct))
            yield return part;
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "embeddings", request, Bearer(ApiKey()), headers, Json, ct);
        if (Property(body, "data") is not { ValueKind: JsonValueKind.Array } data || data.GetArrayLength() == 0)
            throw new JsonException("Nebius did not return embeddings.");
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Missing Nebius embedding response.");
        result.Model = String(body, "model") ?? request.Model;
        return (result, body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Stream == true) throw new ProviderRequestException("Nebius does not support streaming image generation.");
        using var client = CreateClient();
        return await CompatibleImageGeneration.GenerateAsync(client, Id, ApiKey(), request, headers, ct, "images/generations");
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Nebius does not support image edits.");

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (string.IsNullOrWhiteSpace(request.Query) || documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0
            || Array(documents).Any(item => item.ValueKind != JsonValueKind.String) || request.TopN is <= 0)
            throw new ProviderRequestException("Nebius reranking requires a query, a nonempty array of text documents, and a positive topN when supplied.");

        var payload = ReadScoped(Id, request.ProviderOptions, RerankControls);
        Set(payload, "model", request.Model);
        Set(payload, "query", request.Query);
        Set(payload, "documents", documents);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(key), headers, Json, ct);
        var results = Property(raw, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("Nebius did not return reranking results.");
        var ranking = Array(results).Select(result =>
        {
            if (Property(result, "index") is not { ValueKind: JsonValueKind.Number } index || !index.TryGetInt32(out var docIndex)
                || docIndex < 0 || docIndex >= documents.GetArrayLength()
                || Property(result, "relevance_score") is not { ValueKind: JsonValueKind.Number } score
                || !score.TryGetDouble(out var relevance) || !double.IsFinite(relevance))
                throw new JsonException("Nebius returned an invalid reranking result.");
            return new RerankingRanking { Index = docIndex, RelevanceScore = relevance };
        }).OrderByDescending(entry => entry.RelevanceScore).Take(request.TopN ?? int.MaxValue).ToArray();
        var safe = SafeResult(raw, key);
        return new()
        {
            Ranking = ranking,
            ProviderMetadata = Metadata(Id, safe),
            Response = new()
            {
                Id = String(safe, "id"),
                ModelId = String(safe, "model") ?? request.Model,
                Body = safe,
                Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
                    .Where(header => header.Value is not null).ToDictionary(header => header.Key, header => header.Value!)
            }
        };
    }
}
