using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Jina;

public static class JinaRegistration
{
    public static IServiceCollection AddJina(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, JinaProvider.Id, "https://deepsearch.jina.ai/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, JinaProvider.SearchClient, "https://api.jina.ai/v1/");
        return services.AddProvider<JinaProvider>(JinaProvider.Id);
    }
}

internal sealed class JinaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IEmbeddingMetadataProvider, IRerankingProvider, IDecisionsProvider
{
    internal const string Id = "jina";
    internal const string SearchClient = "jina-search";

    protected override string ChatEndpointFor(string model) => model == "jina-ocr-v1"
        ? "https://api.jina.ai/v1/chat/completions" : base.ChatEndpointFor(model);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<(string Id, string Type)>();

        foreach (var model in LegacyModels())
            if (seen.Add((model.Id.ToUpperInvariant(), model.Type.ToUpperInvariant())))
                yield return model;

        JsonElement root;
        using var client = CreateClient(SearchClient);
        try
        {
            root = await NativeHttp.GetAsync<JsonElement>(
            client, "models", authenticate: _ => { }, ct: ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or JsonException)
        { yield break; }

        if (Property(root, "data") is not { ValueKind: JsonValueKind.Array } models) yield break;
        foreach (var item in models.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "id") is not { Length: > 0 } id) continue;
            var normalized = NormalizeModelId(id);
            foreach (var type in ModelTypes(normalized, item))
            {
                if (!seen.Add((normalized, type))) continue;
                var name = String(item, "name");
                var context = Property(item, "context_length");
                yield return new Model
                {
                    Id = normalized,
                    Name = string.IsNullOrWhiteSpace(name) ? normalized : NormalizeModelName(name!),
                    OwnedBy = String(item, "owned_by") ?? "Jina",
                    Type = type,
                    Description = String(item, "description"),
                    ContextWindow = context.ValueKind == JsonValueKind.Number && context.TryGetInt32(out var count) ? count : null
                };
            }
        }
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!HasValidEmbeddingInput(request.Input))
            throw new ProviderRequestException("Nonempty 'input' is required.");
        if (request.Dimensions is <= 0) throw new ProviderRequestException("'dimensions' must be positive.");
        var encoding = request.EncodingFormat?.ToLowerInvariant();
        if (encoding is not (null or "float" or "base64" or "binary" or "ubinary"))
            throw new ProviderRequestException("'encoding_format' must be float, base64, binary, or ubinary.");

        var payload = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in request.AdditionalProperties ?? [])
        {
            var name = key.ToLowerInvariant();
            if (name is "model" or "input" or "dimensions" or "encoding_format" or "user" || name == "embedding_type" && encoding is not null) continue;
            payload[name == "embedding_type" ? name : key] = value;
        }
        payload["model"] = request.Model;
        payload["input"] = request.Input;
        if (request.Dimensions is { } dimensions) payload["dimensions"] = dimensions;
        if (encoding is not null) payload["embedding_type"] = encoding;

        using var client = CreateClient(SearchClient);
        var (root, responseHeaders) = await NativeHttp.PostJsonAsync(client, EmbeddingEndpoint(request.Model), payload, Bearer(ApiKey()), headers, Json, ct);
        var data = Items(root, "data").Select((item, index) =>
        {
            var vector = Property(item, "embedding");
            var multiVector = Property(item, "embeddings");
            var (value, objectType) = vector is { ValueKind: JsonValueKind.Array or JsonValueKind.String }
                ? (vector, "embedding")
                : multiVector is { ValueKind: JsonValueKind.Array or JsonValueKind.String }
                    ? (multiVector, "embeddings")
                    : throw new JsonException("Jina did not return an embedding or multi-vector embedding.");
            return new OpenAIEmbeddingData
            {
                Object = String(item, "object") ?? objectType,
                Index = Int(item, "index") ?? index,
                Embedding = value
            };
        }).ToArray();
        var usage = Property(root, "usage");
        var prompt = Int(usage, "prompt_tokens");
        var total = Int(usage, "total_tokens");
        return (new()
        {
            Object = String(root, "object") ?? "list",
            Model = String(root, "model") ?? request.Model,
            Data = data,
            Usage = new() { PromptTokens = prompt ?? total ?? 0, TotalTokens = total ?? prompt ?? 0 }
        }, root, responseHeaders);
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Documents?.Values is not { ValueKind: JsonValueKind.Array } documents || documents.GetArrayLength() == 0)
            throw new ProviderRequestException("At least one document is required.");
        var payload = new Dictionary<string, object?> { ["model"] = request.Model, ["query"] = request.Query, ["documents"] = documents };
        if (request.TopN is { } top) payload["top_n"] = top;
        if (request.ProviderOptions?.TryGetValue(Id, out var options) == true && options.ValueKind != JsonValueKind.Null)
        {
            if (options.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Jina provider options must be an object.");
            foreach (var property in options.EnumerateObject())
            {
                var name = property.Name.ToLowerInvariant();
                if (name is "model" or "query" or "documents" or "top_n") continue;
                if (name is "return_documents" or "return_embeddings" or "truncation" or "max_doc_length")
                {
                    if (property.Value.ValueKind == JsonValueKind.Null) continue;
                    var valid = name == "max_doc_length"
                        ? property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out _)
                        : property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False;
                    if (!valid) throw new ProviderRequestException($"Invalid Jina option '{name}'.");
                    payload[name] = property.Value;
                }
                else payload[property.Name] = property.Value;
            }
        }

        using var client = CreateClient(SearchClient);
        var (root, responseHeaders) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(ApiKey()), headers, Json, ct);
        return new()
        {
            Ranking = Items(root, "results").Select(item => new RerankingRanking
            {
                Index = Int(item, "index") ?? throw new JsonException("Jina did not return a ranking index."),
                RelevanceScore = Property(item, "relevance_score") is { ValueKind: JsonValueKind.Number } score && score.TryGetDouble(out var value)
                    ? value : throw new JsonException("Jina did not return a relevance score.")
            }).ToArray(),
            ProviderMetadata = new() { [Id] = root },
            Response = new()
            {
                Id = String(root, "id"),
                ModelId = request.Model,
                Timestamp = DateTime.UtcNow,
                Body = root,
                Headers = responseHeaders.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase)
            }
        };
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient(SearchClient);
        return await KeyedDecisions.SendSystemOneAsync(client, Id, ApiKey(), request, headers, ct);
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient(SearchClient);
        return await KeyedDecisions.SendAsync(client, Id, ApiKey(), request, headers, ct);
    }

    private static IEnumerable<JsonElement> Items(JsonElement body, string name) => Property(body, name) is { ValueKind: JsonValueKind.Array } items
        ? items.EnumerateArray() : throw new JsonException($"Jina did not return a '{name}' array.");

    private static int? Int(JsonElement body, string name)
        => Property(body, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var count) ? count : null;

    private static IEnumerable<Model> LegacyModels()
    {
        yield return new() { Id = "jina-deepsearch-v1", Name = "jina-deepsearch-v1", OwnedBy = "Jina", Type = "model", Created = 1740787200 };
        yield return new() { Id = "jina-decision-v1", Name = "jina-decision-v1", OwnedBy = "Jina", Type = "decision" };
        foreach (var id in new[] { "jina-ocr-v1", "jina-reranker-v3.5", "jina-reranker-v3", "jina-reranker-m0", "jina-colbert-v2",
            "jina-reranker-v2-base-multilingual", "jina-reranker-v1-tiny-en", "jina-reranker-v1-turbo-en", "jina-reranker-v1-base-en", "jina-colbert-v1-en",
            "jina-embeddings-v3", "jina-embeddings-v4", "jina-clip-v2", "jina-code-embeddings-0.5b", "jina-code-embeddings-1.5b",
            "jina-embeddings-v5-omni-nano", "jina-embeddings-v5-omni-small", "jina-embeddings-v5.1-omni-nano", "jina-embeddings-v5.1-omni-small",
            "jina-embeddings-v5-text-nano", "jina-embeddings-v5-text-small" })
        {
            foreach (var type in ModelTypes(id))
                yield return new() { Id = id, Name = id, OwnedBy = "Jina", Type = type, ContextWindow = LegacyContextWindow(id) };
        }
    }

    private static int? LegacyContextWindow(string id) => id switch
    {
        "jina-reranker-v3.5" => 131072,
        "jina-reranker-v3" => 134144,
        "jina-reranker-m0" => 10240,
        "jina-reranker-v2-base-multilingual" => 1024,
        "jina-reranker-v1-tiny-en" or "jina-reranker-v1-turbo-en" or "jina-reranker-v1-base-en" or "jina-colbert-v2"
            or "jina-colbert-v1-en" or "jina-embeddings-v3" or "jina-clip-v2" => 8192,
        "jina-ocr-v1" or "jina-embeddings-v4" or "jina-code-embeddings-0.5b" or "jina-code-embeddings-1.5b"
            or "jina-embeddings-v5-omni-small" or "jina-embeddings-v5-text-small" or "jina-embeddings-v5.1-omni-small" => 32768,
        "jina-embeddings-v5-omni-nano" or "jina-embeddings-v5-text-nano" or "jina-embeddings-v5.1-omni-nano" => 8192,
        _ => null
    };

    private static IEnumerable<string> ModelTypes(string id, JsonElement? item = null)
    {
        if (id.StartsWith("jina-decision", StringComparison.OrdinalIgnoreCase)) return ["decision"];
        if (id.StartsWith("jina-reranker", StringComparison.OrdinalIgnoreCase))
            return ["reranking"];
        if (id.StartsWith("jina-colbert", StringComparison.OrdinalIgnoreCase))
            return ["reranking", "embedding"];
        if (id.Contains("embedding", StringComparison.OrdinalIgnoreCase) || id.StartsWith("jina-clip", StringComparison.OrdinalIgnoreCase))
            return ["embedding"];
        if (id is "jina-deepsearch-v1" or "jina-ocr-v1") return ["model"];
        if (item is { ValueKind: JsonValueKind.Object })
        {
            var outputs = Array(Property(item.Value, "output_modalities"))
                .Where(modality => modality.ValueKind == JsonValueKind.String)
                .Select(modality => modality.GetString())
                .Where(modality => !string.IsNullOrWhiteSpace(modality))
                .Select(modality => modality!.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (outputs.Contains("embeddings")) return ["embedding"];
            if (outputs.Contains("text")) return ["model"];
        }
        return [];
    }

    private static bool HasValidEmbeddingInput(JsonElement input) => input.ValueKind switch
    {
        JsonValueKind.String => !string.IsNullOrWhiteSpace(input.GetString()),
        JsonValueKind.Array => input.GetArrayLength() > 0,
        JsonValueKind.Object => input.EnumerateObject().Any(),
        _ => false
    };

    private static string EmbeddingEndpoint(string model)
        => model.StartsWith("jina-colbert", StringComparison.OrdinalIgnoreCase) ? "multi-vector" : "embeddings";

    private static string NormalizeModelId(string id) => id.StartsWith("jina-ai/", StringComparison.OrdinalIgnoreCase) ? id["jina-ai/".Length..] : id;
    private static string NormalizeModelName(string name) => name.StartsWith("jina-ai/", StringComparison.OrdinalIgnoreCase)
        ? name["jina-ai/".Length..] : name;
}
