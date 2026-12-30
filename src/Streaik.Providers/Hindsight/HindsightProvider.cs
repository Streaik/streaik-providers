using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class HindsightRegistration
{
    public static IServiceCollection AddHindsight(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HindsightProvider.Id, "https://inference.hindsight.ai/v1/");
        return services.AddProvider<HindsightProvider>(HindsightProvider.Id);
    }
}

internal sealed partial class HindsightProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : DirectSystemOneProvider(clients, credentials, Id), IEmbeddingMetadataProvider, IRerankingProvider
{
    internal const string Id = "hindsight";
    private readonly IProviderCredentials keys = credentials;
    private (string Key, JsonElement Rows)? snapshot;

    private async Task<JsonElement> CatalogAsync(string key, CancellationToken ct)
    {
        if (snapshot is { } cached && cached.Key == key) return cached.Rows;
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct);
        if (Property(catalog, "data") is not { ValueKind: JsonValueKind.Array } rows) throw new JsonException("Missing Hindsight models.");
        snapshot = (key, rows);
        return rows;
    }

    private static string? Role(JsonElement row) => (String(row, "group"), String(row, "endpoint")) switch
    {
        ("embedding", "/v1/embeddings") => "embedding",
        ("rerank", "/v1/rerank") => "reranking",
        ("decision", "/v1/systemone") => "decision",
        _ => null
    };

    private static decimal? Rate(JsonElement row)
        => decimal.TryParse(String(Property(row, "pricing"), "input_per_million"), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var rate) && rate >= 0 ? rate / 1_000_000m : null;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (keys.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        HashSet<(string, string)> seen = [];
        foreach (var row in Array(await CatalogAsync(key, ct)))
        {
            if (String(row, "id") is not { Length: > 0 } id || Role(row) is not { } role || !seen.Add((id, role))) continue;
            yield return new() { Id = id, Type = role, OwnedBy = String(row, "owned_by") ?? Id, Name = String(row, "display_name") ?? id,
                Description = String(row, "description"), Pricing = Rate(row) is { } input ? new() { Input = input, Output = 0 } : null };
        }
    }

    internal async Task<decimal?> CostAsync(string model, string role, JsonElement count, CancellationToken ct)
    {
        if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt64(out var tokens) || tokens < 0) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var rows = await CatalogAsync(RequiredKey(keys, Id), timeout.Token);
            var match = Array(rows).FirstOrDefault(row => String(row, "id") == model && Role(row) == role);
            return tokens * Rate(match);
        }
        // A failed rate lookup must not discard a completed, possibly billable inference.
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException or OverflowException)
        {
            return null;
        }
    }

    private static async Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostAsync(HttpClient client, string path,
        JsonElement payload, string key, CancellationToken ct)
    {
        // Inference rejects chunked requests with 411. Buffer once, including System One and image documents.
        using var request = NativeHttp.Post(path, payload, NativeHttp.Bearer(key), MediaJob.EmptyHeaders, Json, "application/json");
        await request.Content!.LoadIntoBufferAsync(ct);
        using var response = await NativeHttp.SendAsync(client, request, ct, raw => String(raw, "detail"));
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return (body, NativeHttp.SafeResponseMetadataHeaders(response).ToDictionary(x => x.Key, x => (string?)x.Value, StringComparer.OrdinalIgnoreCase));
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Input.ValueKind != JsonValueKind.String && !(request.Input.ValueKind == JsonValueKind.Array && request.Input.GetArrayLength() > 0
            && Array(request.Input).All(x => x.ValueKind == JsonValueKind.String)))
            throw new ProviderRequestException("Hindsight embeddings require text or a list of strings.", 422);
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        using var client = CreateClient();
        var (body, responseHeaders) = await PostAsync(client, "embeddings", JsonSerializer.SerializeToElement(payload, Json), RequiredKey(keys, Id), ct);
        if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing Hindsight embeddings.");
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json)!;
        if (Property(Property(body, "usage"), "total_tokens").ValueKind != JsonValueKind.Number) result.Usage = null!;
        return (result, body, responseHeaders);
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents.Values;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0) throw new ProviderRequestException("Missing Hindsight documents.");
        foreach (var doc in Array(documents))
        {
            if (doc.ValueKind == JsonValueKind.String) continue;
            if (String(doc, "type") == "image")
            {
                var url = String(doc, "url");
                if (url != null ? !InlineImage(url) : !Base64(String(doc, "b64")))
                    throw new ProviderRequestException("Hindsight requires inline PNG or JPEG documents.", 422);
            }
            else if (String(doc, "text") == null) throw new ProviderRequestException("Invalid Hindsight document.");
        }
        var options = ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" });
        Set(options, "model", request.Model);
        Set(options, "query", request.Query);
        options["documents"] = documents;
        if (request.TopN is { } n) Set(options, "top_n", n);
        using var client = CreateClient();
        var key = RequiredKey(keys, Id);
        var (raw, upstream) = await PostAsync(client, "rerank", JsonSerializer.SerializeToElement(options, Json), key, ct);
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing Hindsight rankings.");
        var cost = await CostAsync(request.Model, "reranking", Property(Property(Property(raw, "meta"), "billed_units"), "input_tokens"), ct);
        var safe = SafeResult(raw, key);
        return new() { Ranking = Array(results).Select(row => new RerankingRanking { Index = Property(row, "index").GetInt32(),
                RelevanceScore = Property(row, "relevance_score").GetDouble() }).ToArray(),
            ProviderMetadata = ReportedProviderCost.Attach(Metadata(Id, safe), cost),
            Response = new() { ModelId = request.Model, Id = String(safe, "id"), Body = safe, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaderValues(upstream) } };
    }

    private static bool Base64(string? value) => !string.IsNullOrEmpty(value) && System.Buffers.Text.Base64.IsValid(value);
    private static bool InlineImage(string url) => (url.StartsWith("data:image/png;base64,", StringComparison.Ordinal)
        || url.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal)) && Base64(url[(url.IndexOf(',') + 1)..]);
}
