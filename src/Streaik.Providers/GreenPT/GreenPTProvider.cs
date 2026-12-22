using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.GreenPT;

public static class GreenPTProviderRegistration
{
    public static IServiceCollection AddGreenPT(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GreenPTProvider.Id, "https://api.greenpt.ai/v1/");
        return services.AddProvider<GreenPTProvider>(GreenPTProvider.Id);
    }
}

internal sealed partial class GreenPTProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IRerankingProvider, IDecisionsProvider
{
    internal const string Id = "greenpt";
    private const string DecisionModel = "metis", OcrModel = "green-ocr", SearchModel = "green-web-search", ScrapeModel = "scraper";
    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    private static readonly (string Id, string Type)[] NativeModels =
        [(DecisionModel, "decision"), ("green-rerank", "reranking"), ("green-s", "transcription"), ("green-s-pro", "transcription"),
         (OcrModel, "language"), (SearchModel, "language"), (ScrapeModel, "language")];

    private static string ModelType(string id, string? type)
        => NativeModels.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Type
            ?? (id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : type is "embedding" or "language" ? type : "language");

    protected override string ReadModelType(JsonElement row) => ModelType(String(row, "id") ?? "", String(row, "type"));

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<(string, string)>();
        await foreach (var model in base.ListModelsAsync(ct))
            if (seen.Add((model.Id, model.Type ?? "language"))) yield return model;
        foreach (var (id, type) in NativeModels)
            if (seen.Add((id, type))) yield return new() { Id = id, Name = id, Type = type, OwnedBy = "GreenPT" };
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (string.IsNullOrWhiteSpace(request.Query) || documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0 || request.TopN is <= 0)
            throw new ProviderRequestException("GreenPT reranking requires a query, documents and a positive topN if supplied.");
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "query", request.Query);
        body["documents"] = documents;
        if (request.TopN is { } n) NativeMediaOptions.Set(body, "top_n", n);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", body, Bearer(key), headers, Json, ct);
        raw = NativeMediaOptions.SafeResult(raw, key);
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing GreenPT reranking results.");
        return new()
        {
            Ranking = results.EnumerateArray().Select(x => new RerankingRanking { Index = x.GetProperty("index").GetInt32(), RelevanceScore = x.GetProperty("relevance_score").GetDouble() }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Response = new() { ModelId = request.Model, Body = raw,
                Id = String(raw, "id"), Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(x => x.Key, x => x.Value ?? "") }
        };
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        CheckDecisionModel(request.Model);
        using var client = CreateClient();
        return await KeyedDecisions.SendAsync(client, Id, ApiKey(), request, headers, ct, greenPT: true);
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        CheckDecisionModel(request.Model);
        using var client = CreateClient();
        return await KeyedDecisions.SendSystemOneAsync(client, Id, ApiKey(), request, headers, ct, greenPT: true);
    }

    private static void CheckDecisionModel(string model)
    {
        if (model != DecisionModel) throw new ProviderRequestException("GreenPT Decisions supports metis.", 422);
    }
}
