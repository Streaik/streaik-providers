using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.CARouter;

public static class CARouterRegistration
{
    public static IServiceCollection AddCARouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "carouter", "https://carouter.ai/v1/");
        return services.AddProvider<CARouterProvider>("carouter");
    }
}

internal sealed class CARouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IRerankingProvider
{
    private const string Id = "carouter";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id);
    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is "model" or "llm")
                model.Type = model.Id.Contains("rerank", StringComparison.OrdinalIgnoreCase) ? "reranking"
                    : model.Id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";
            yield return model;
        }
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var price = ProviderPrices.ReadPair(Property(model, "pricing"), "input_per_million", "output_per_million");
        if (price is null) return null;
        price.Input /= 1_000_000m;
        price.Output /= 1_000_000m;
        return price;
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var values = request.Documents?.Values ?? default;
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0 || request.TopN is <= 0 || string.IsNullOrWhiteSpace(request.Query))
            throw new ProviderRequestException("CARouter reranking requires a query, documents, and a positive topN when supplied.");

        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "query", request.Query);
        NativeMediaOptions.Set(payload, "documents", Array(values).Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText()).ToArray());
        if (request.TopN is { } top) NativeMediaOptions.Set(payload, "top_n", top);

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(ApiKey()), headers, Json, ct);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        var results = Property(body, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("Missing CARouter reranking results.");
        var ranking = Array(results).Select(item => new RerankingRanking
        {
            Index = item.GetProperty("index").GetInt32(), RelevanceScore = item.GetProperty("relevance_score").GetDouble()
        }).OrderByDescending(item => item.RelevanceScore).Take(request.TopN ?? int.MaxValue).ToArray();
        var metadata = NativeMediaOptions.Metadata(Id, body);
        var cost = ProviderPrices.TokenPrice(Property(Property(body, "usage"), "cost"));
        if (cost is null && responseHeaders.TryGetValue("x-carouter-cost", out var raw)
            && decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var headerCost)) cost = headerCost;
        if (cost is >= 0) metadata["gateway"] = JsonSerializer.SerializeToElement(new { cost, currency = "USD" }, Json);
        return new()
        {
            Ranking = ranking, ProviderMetadata = metadata,
            Warnings = string.Equals(request.Documents!.Type, "text", StringComparison.OrdinalIgnoreCase) ? []
                : [new { type = "unsupported", feature = "documents.type", details = "Documents are forwarded as strings." }],
            Response = new() { Body = body, Id = String(body, "id"), ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = responseHeaders.ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) }
        };
    }
}
