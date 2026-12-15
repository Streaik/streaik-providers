using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal static class ZenRerank
{
    internal static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "query", "documents", "top_n", "topN", "stream" };

    internal static JsonElement Documents(RerankingRequest request)
        => request.Documents?.Values is { ValueKind: JsonValueKind.Array } documents && documents.GetArrayLength() > 0
            && !string.IsNullOrWhiteSpace(request.Query) ? documents
            : throw new ProviderRequestException("Reranking requires a query and at least one document.");

    internal static async Task<RerankingResponse> SendAsync<T>(HttpClient client, string provider, string path, string key,
        RerankingRequest request, int count, T payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, path, payload, NativeHttp.Bearer(key), headers, Json, ct);
        var results = Property(raw, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("Missing reranking results.");
        var ranking = Array(results).Select(item =>
        {
            if (Property(item, "index") is not { ValueKind: JsonValueKind.Number } index || !index.TryGetInt32(out var i) || i < 0 || i >= count
                || Property(item, "relevance_score") is not { ValueKind: JsonValueKind.Number } value
                || !value.TryGetDouble(out var score) || !double.IsFinite(score)) throw new JsonException("Invalid reranking result.");
            return new RerankingRanking { Index = i, RelevanceScore = score };
        }).Take(request.TopN ?? int.MaxValue).ToArray();
        var safe = SafeResult(raw, key);
        return new() { Ranking = ranking, ProviderMetadata = Metadata(provider, safe), Response = new()
        {
            Id = String(safe, "id") ?? upstream.GetValueOrDefault("x-request-id"), ModelId = String(safe, "model") ?? request.Model,
            Body = safe, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
                .Where(header => header.Value is not null).ToDictionary(header => header.Key, header => header.Value!)
        } };
    }
}

internal static class ZenModelType
{
    internal static string For(string model)
    {
        var id = model.Split('/').Last().ToLowerInvariant();
        if (id.Contains("rerank")) return "reranking";
        if (id.Contains("embed")) return "embedding";
        if (id.Contains("whisper") || id.Contains("transcri") || id.Contains("paraformer") || id.Contains("-stt") || id.Contains("-asr")) return "transcription";
        if (id.Contains("tts") || id.Contains("speech") || id.Contains("cosyvoice")) return "speech";
        if (id.Contains("systemone") || id == "system-one") return "decision";
        if (id.StartsWith("vidu") || id.Contains("seedance") || id.StartsWith("veo") || id.Contains("video")) return "video";
        if (id.Contains("gpt-image") || id.Contains("wan2.7-image") || id.Contains("-image-generation") || id.Contains("-image-preview")
            || id.StartsWith("flux") || id.StartsWith("dall-e") || id.Contains("seedream") || id.Contains("imagen") || id.Contains("nano-banana")) return "image";
        return "language";
    }
}
