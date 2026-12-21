using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.SovereignEG;

internal sealed partial class SovereignEGProvider : IRerankingProvider
{
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "query", "documents", "top_n" };

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() is < 1 or > 1000
            || documents.EnumerateArray().Any(item => item.ValueKind is not (JsonValueKind.String or JsonValueKind.Object))
            || string.IsNullOrWhiteSpace(request.Query) || request.TopN is <= 0)
            throw new ProviderRequestException("SovereignEG reranking requires a query, 1–1,000 text or object documents, and a positive topN if supplied.", 422);

        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankControls);
        foreach (var name in payload.Keys.Where(name => name is not ("return_documents" or "max_tokens_per_doc" or "truncation" or "user")).ToArray())
            payload.Remove(name);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "query", request.Query);
        payload["documents"] = documents;
        if (request.TopN is { } topN) NativeMediaOptions.Set(payload, "top_n", topN);

        var key = ApiKey();
        using var client = CreateClient();
        var (native, upstreamHeaders) = await NativeHttp.PostJsonAsync(client, CompatiblePath("rerank"), payload, Bearer(key), headers, Json, ct);
        var results = Property(native, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("SovereignEG returned no reranking results.");
        var ranking = new List<RerankingRanking>(results.GetArrayLength());
        foreach (var result in results.EnumerateArray())
        {
            if (Property(result, "index") is not { ValueKind: JsonValueKind.Number } index || !index.TryGetInt32(out var i)
                || i < 0 || i >= documents.GetArrayLength() || Property(result, "relevance_score") is not { ValueKind: JsonValueKind.Number } score
                || !score.TryGetDouble(out var relevance) || !double.IsFinite(relevance))
                throw new JsonException("Invalid SovereignEG reranking result.");
            ranking.Add(new() { Index = i, RelevanceScore = relevance });
        }

        var safe = NativeMediaOptions.SafeResult(native, key);
        return new()
        {
            Ranking = ranking,
            Response = new()
            {
                Id = String(safe, "id") ?? upstreamHeaders.GetValueOrDefault("x-request-id"),
                ModelId = $"{Id}/{String(safe, "model") ?? request.Model}", Timestamp = DateTime.UtcNow
            },
            // usage.cost is EGP, not a USD gateway price.
            ProviderMetadata = new() { [Id] = safe }
        };
    }
}
