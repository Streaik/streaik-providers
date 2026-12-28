using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OrqRouter;

public static class OrqRouterRegistration
{
    public static IServiceCollection AddOrqRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OrqRouterProvider.Id, "https://my.orq.ai/v3/router/");
        PublicMediaDelivery.AddClient(services, OrqRouterProvider.Assets);
        return services.AddProvider<OrqRouterProvider>(OrqRouterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class OrqRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleBatchGatewayAudio(clients, credentials, Id, messagesPath: "/v3/anthropic/v1/messages"),
      IResponsesProvider, IRerankingProvider, IImageProvider, IStreamingImagesProvider
{
    internal const string Id = "orqrouter";
    internal const string Assets = "orqrouter-assets";
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "/v2/router/models", Bearer(key), ct);
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Text.StreamResponseAsync(request, headers, ct);

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var docs = request.Documents?.Values ?? default;
        if (docs.ValueKind != JsonValueKind.Array || docs.GetArrayLength() == 0 || docs.EnumerateArray().Any(doc => doc.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("OrqRouter reranking requires a nonempty array of strings.");
        if (string.IsNullOrWhiteSpace(request.Query)) throw new ProviderRequestException("A reranking query is required.");
        if (request.TopN is <= 0) throw new ProviderRequestException("topN must be positive.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "query", request.Query);
        NativeMediaOptions.Set(payload, "documents", docs);
        if (request.TopN is { } count) NativeMediaOptions.Set(payload, "top_n", count);

        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(key), headers, Json, ct);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var results = Property(safe, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("OrqRouter did not return reranking results.");
        var ranking = results.EnumerateArray().Select(row => new RerankingRanking
        {
            Index = ProviderModelJson.ReadInt32(row, "index") is >= 0 and var index && index < docs.GetArrayLength()
                ? index : throw new JsonException("Invalid OrqRouter result index."),
            RelevanceScore = ProviderPrices.TokenPrice(Property(row, "relevance_score")) is { } score
                ? (double)score : throw new JsonException("Missing OrqRouter relevance score.")
        }).OrderByDescending(row => row.RelevanceScore).Take(request.TopN ?? docs.GetArrayLength()).ToArray();
        return new()
        {
            Ranking = ranking,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { ModelId = String(safe, "model") ?? request.Model, Timestamp = DateTime.UtcNow, Id = String(safe, "id"), Body = safe,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(field => field.Value is not null
                    && !field.Value.Contains(key, StringComparison.Ordinal)).ToDictionary(field => field.Key, field => field.Value!) }
        };
    }
}
