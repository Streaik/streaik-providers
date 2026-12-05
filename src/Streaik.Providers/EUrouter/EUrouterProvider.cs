using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EUrouter;

public static class EUrouterProviderRegistration
{
    public static IServiceCollection AddEUrouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EUrouterProvider.Id, "https://api.eurouter.ai/api/v1/");
        return services.AddProvider<EUrouterProvider>(EUrouterProvider.Id);
    }
}

internal sealed partial class EUrouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IRerankingProvider
{
    internal const string Id = "eurouter";
    private readonly BearerTextEndpoints _responses = new(clients, credentials, Id);
    private JsonElement _catalog;

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(await CatalogAsync(ct), "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model) continue;
            var name = String(item, "name") ?? model;
            var providers = Array(Property(item, "providers")).Where(provider => !string.IsNullOrWhiteSpace(String(provider, "slug"))).ToArray();
            foreach (var entry in providers.Length == 0 ? [default(JsonElement)] : providers)
            {
                var slug = String(entry, "slug");
                var id = slug is null ? model : $"{slug}/{model}";
                if (!seen.Add(id)) continue;
                var endpoints = Array(Property(item, "supported_api_endpoints")).Select(x => x.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                yield return new() { Id = id, Name = slug is null ? name : $"{name} ({String(entry, "name") ?? slug})", OwnedBy = slug ?? Id,
                    Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                    ContextWindow = Property(item, "context_length") is { ValueKind: JsonValueKind.Number } context && context.TryGetInt32(out var length) ? length : null,
                    Type = String(item, "type") ?? ModelType(model, endpoints), Pricing = Pricing(item) };
            }
        }
    }

    protected override ModelPricing? Pricing(JsonElement item)
    {
        var pricing = Property(item, "pricing");
        var result = ProviderPrices.ReadPair(pricing, "prompt", "completion");
        if (result is null) return null;
        result.InputCacheRead = ProviderPrices.TokenPrice(Property(pricing, "input_cache_read"));
        result.InputCacheWrite = ProviderPrices.TokenPrice(Property(pricing, "input_cache_write"));
        return result;
    }

    internal async Task<bool> SupportsResponsesAsync(string model, CancellationToken ct)
    {
        _ = ApiKey();
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            foreach (var item in Array(Property(await CatalogAsync(lookup.Token), "data")))
                if (String(item, "id") is { } id && (id.Equals(model, StringComparison.OrdinalIgnoreCase)
                    || Array(Property(item, "providers")).Any(provider => String(provider, "slug") is { } slug
                        && $"{slug}/{id}".Equals(model, StringComparison.OrdinalIgnoreCase))))
                    return Array(Property(item, "supported_api_endpoints")).Any(endpoint => endpoint.ValueKind == JsonValueKind.String
                        && string.Equals(endpoint.GetString(), "responses", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        { /* Catalog availability must not prevent a Chat Completions turn. */ }
        return false;
    }

    private async Task<JsonElement> CatalogAsync(CancellationToken ct)
    {
        if (_catalog.ValueKind == JsonValueKind.Object) return _catalog;
        using var client = CreateClient();
        return _catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", ChatAuth(), ct);
    }

    private static string ModelType(string model, HashSet<string> endpoints)
    {
        if (endpoints.Contains("responses") || endpoints.Contains("chat/completions")) return "language";
        if (endpoints.Contains("embeddings") || model.Contains("embed", StringComparison.OrdinalIgnoreCase)) return "embedding";
        if (endpoints.Contains("rerank") || model.Contains("rerank", StringComparison.OrdinalIgnoreCase)) return "reranking";
        if (model.Contains("voxtral", StringComparison.OrdinalIgnoreCase)) return "language";
        if (endpoints.Contains("audio/transcriptions") || model.Contains("whisper", StringComparison.OrdinalIgnoreCase)) return "transcription";
        if (endpoints.Contains("audio/speech") || model.Contains("tts", StringComparison.OrdinalIgnoreCase)) return "speech";
        return "language";
    }

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0 || request.TopN is <= 0
            || documents.EnumerateArray().Any(doc => doc.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(doc.GetString())))
            throw new ProviderRequestException("EUrouter rerank requires nonempty text documents and a positive topN when supplied.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "query", request.Query);
        NativeMediaOptions.Set(payload, "documents", documents);
        if (request.TopN is { } top) NativeMediaOptions.Set(payload, "top_n", top);
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, ChatAuth(), headers, Json, ct);
        var body = NativeMediaOptions.SafeResult(raw, ApiKey());
        var results = Property(body, "results");
        var ranking = Array(results).Select(item => ReadRank(item, documents.GetArrayLength())).OrderByDescending(item => item.RelevanceScore)
            .Take(request.TopN ?? int.MaxValue).ToArray();
        List<object> warnings = [];
        if (!string.Equals(request.Documents!.Type, "text", StringComparison.OrdinalIgnoreCase))
            warnings.Add(new { type = "unsupported", feature = "documents.type" });
        if (results.ValueKind != JsonValueKind.Array) warnings.Add(new { type = "provider_response_missing_field", feature = "results" });
        var metadata = NativeMediaOptions.Metadata(Id, body);
        if (ProviderPrices.TokenPrice(Property(Property(body, "usage"), "cost")) is >= 0 and var cost)
            metadata["gateway"] = JsonSerializer.SerializeToElement(new { cost }, Json);
        return new() { Ranking = ranking, Warnings = warnings, ProviderMetadata = metadata, Response = new() {
            Id = String(body, "id"), ModelId = String(body, "model") ?? request.Model, Timestamp = DateTime.UtcNow,
            Headers = SafeHeaders(upstream), Body = body } };
    }

    private static Dictionary<string, string> SafeHeaders(Dictionary<string, string?> headers) => NativeHttp.SafeResponseMetadataHeaders(headers)
        .Where(field => field.Value is not null).ToDictionary(field => field.Key, field => field.Value!, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n", "topN" };

    private static RerankingRanking ReadRank(JsonElement item, int documentCount)
    {
        if (Property(item, "index") is not { ValueKind: JsonValueKind.Number } index || !index.TryGetInt32(out var i) || i < 0 || i >= documentCount
            || Property(item, "relevance_score") is not { ValueKind: JsonValueKind.Number } score || !score.TryGetSingle(out var s) || !float.IsFinite(s))
            throw new JsonException("Invalid provider rerank result.");
        return new() { Index = i, RelevanceScore = s };
    }
}
