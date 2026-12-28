using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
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
        ProviderServiceCollectionExtensions.AddClient(services, JinaProvider.ReaderClient, "https://r.jina.ai/");
        return services.AddProvider<JinaProvider>(JinaProvider.Id);
    }
}

internal sealed class JinaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IEmbeddingMetadataProvider, IRerankingProvider, IDecisionsProvider
{
    internal const string Id = "jina";
    internal const string SearchClient = "jina-search";
    internal const string ReaderClient = "jina-reader";
    internal const string OcrModel = "jina-ocr-v1";
    private const string DeepSearchModel = "jina-deepsearch-v1";
    private const string VlmModel = "jina-vlm";
    private const string NativeVlmModel = "jina-vlm-v1";
    private const string ReaderModel = "ReaderLM-v2";
    private const string ReaderSelector = "readerlm-v2";

    internal static bool IsReader(string model) => model.Equals(ReaderModel, StringComparison.OrdinalIgnoreCase);
    internal static bool IsOcr(string model) => model.Equals(OcrModel, StringComparison.OrdinalIgnoreCase);
    private static bool IsVlm(string model) => model.Equals(VlmModel, StringComparison.OrdinalIgnoreCase)
        || model.Equals(NativeVlmModel, StringComparison.OrdinalIgnoreCase);

    // Reader's response-mode schema only exposes v2; the 0.5B and 1.5B model cards only document local inference.
    private static bool IsUnhostedReader(string model) => model.Equals("reader-lm-0.5b", StringComparison.OrdinalIgnoreCase)
        || model.Equals("reader-lm-1.5b", StringComparison.OrdinalIgnoreCase);

    protected override string ChatEndpointFor(string model) => IsOcr(model) ? "https://api.jina.ai/v1/chat/completions"
        : IsVlm(model) ? "https://api-beta-vlm.jina.ai/v1/chat/completions" : base.ChatEndpointFor(model);

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        if (IsUnhostedReader(request.Model)) throw new ProviderRequestException("This ReaderLM variant has no supported Jina hosted endpoint.", 422);
        // The Search Foundation catalog uses jina-vlm, but the beta chat host advertises jina-vlm-v1.
        if (IsVlm(request.Model)) request.Model = NativeVlmModel;
        else if (IsOcr(request.Model))
        {
            request.Model = OcrModel;
            request.MaxCompletionTokens ??= request.MaxTokens;
            request.MaxTokens = null;
        }
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsReader(request.Model) ? ReadUrlsAsync(request, headers, ct) : base.CompleteChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (IsReader(request.Model))
        {
            // Reader streams page snapshots, not append-only deltas. Emit the final Markdown like other OCR tasks.
            yield return NativeTextTask.Completed(await ReadUrlsAsync(request, headers, ct));
            yield break;
        }
        await foreach (var update in base.StreamChatAsync(request, headers, ct)) yield return update;
    }

    private async Task<ChatCompletion> ReadUrlsAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        if (request.Functions?.Any() == true || request.FunctionCall is not null || request.NumberOfChoices is > 1)
            throw new ProviderRequestException("Jina ReaderLM does not accept function calls or multiple choices.", 422);
        var documents = NativeDocumentChat.Read(request, allowUrl: true, providerValidatesUrl: true, required: false);
        if (documents.Length == 0 || documents.Any(document => document.Url is null))
            throw new ProviderRequestException("Jina ReaderLM requires HTTP(S) URL attachments in the latest user message.", 422);

        var payload = NativeDocumentChat.Options(request, Id, ["url", "respondWith", "html", "pdf", "file", "jsonSchema"]);
        var key = ApiKey();
        using var client = CreateClient(ReaderClient);
        var pages = new List<object>(documents.Length);
        var markdown = new List<string>(documents.Length);
        int? input = null, output = null, total = null;
        foreach (var document in documents)
        {
            NativeMediaOptions.Set(payload, "url", document.Url!);
            // Only the fixed Reader endpoint receives the API key. Reader, not the gateway, fetches the URL.
            var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, "", payload, requestHeaders =>
            {
                Bearer(key)(requestHeaders);
                requestHeaders.Add("X-Respond-With", ReaderSelector);
            }, headers, Json, ct, errorCode: error => String(error, "name"));
            var safe = NativeMediaOptions.SafeResult(body, key, document.Url);
            var data = Property(safe, "data");
            markdown.Add(String(data, "content") ?? throw new JsonException("Jina Reader did not return Markdown content."));
            var usage = Property(Property(safe, "meta"), "usage");
            if (usage.ValueKind != JsonValueKind.Object) usage = Property(data, "usage");
            var pageInput = Int(usage, "inputTokens");
            var pageOutput = Int(usage, "outputTokens");
            var pageTotal = Int(usage, "totalTokens") ?? Int(usage, "tokens");
            input = Sum(input, pageInput);
            output = Sum(output, pageOutput);
            total = Sum(total, pageTotal ?? Sum(pageInput, pageOutput));
            var safeHeaders = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(NativeHttp.SafeResponseMetadataHeaders(responseHeaders), Json), key, document.Url);
            pages.Add(new { document.Filename, response = safe, headers = safeHeaders });
        }
        var result = NativeTextTask.Result(ReaderModel, Id, string.Join("\n\n", markdown), new { files = pages });
        // Keep measured/scaled token counts in native metadata; never infer a prompt count from a billed total.
        if (total.HasValue) result.Usage = new() { PromptTokens = input ?? 0, CompletionTokens = output ?? 0, TotalTokens = total.Value };
        return result;

        static int? Sum(int? a, int? b) => b is null ? a : checked((a ?? 0) + b.Value);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<(string Id, string Type)>();

        foreach (var model in LegacyModels())
            if (SeenFirst(model.Id, model.Type))
                yield return model;

        JsonElement root = default;
        using var client = CreateClient(SearchClient);
        try
        {
            root = await NativeHttp.GetAsync<JsonElement>(
                client, "models", authenticate: _ => { }, ct: ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or JsonException)
        { /* Keep the fallback catalog available. */ }

        foreach (var item in Array(Property(root, "data")))
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "id") is not { Length: > 0 } id) continue;
            var normalized = NormalizeModelId(id);
            if (IsUnhostedReader(normalized)) continue;
            if (IsReader(normalized)) normalized = ReaderModel;
            else if (IsVlm(normalized)) normalized = VlmModel;
            else if (IsOcr(normalized)) normalized = OcrModel;
            foreach (var type in ModelTypes(normalized, item))
            {
                if (!SeenFirst(normalized, type)) continue;
                var name = String(item, "name");
                yield return new Model
                {
                    Id = normalized,
                    Name = string.IsNullOrWhiteSpace(name) ? normalized : NormalizeModelName(name!),
                    OwnedBy = String(item, "owned_by") ?? "Jina",
                    Type = type,
                    Description = String(item, "description"),
                    ContextWindow = Int(item, "context_length") ?? LegacyContextWindow(normalized),
                    MaxTokens = type == "language" && Int(item, "max_output_length") is > 0 and var max ? max : null
                };
            }
        }

        foreach (var id in new[] { DeepSearchModel, OcrModel, VlmModel, ReaderModel })
            if (SeenFirst(id, "language")) yield return new()
            {
                Id = id, Name = id, OwnedBy = "Jina", Type = "language", ContextWindow = LegacyContextWindow(id),
                Created = id == DeepSearchModel ? 1740787200 : 0
            };

        bool SeenFirst(string id, string type) => seen.Add((id.ToUpperInvariant(), type.ToUpperInvariant()));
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
        yield return new() { Id = "jina-decision-v1", Name = "jina-decision-v1", OwnedBy = "Jina", Type = "decision" };
        foreach (var id in new[] { "jina-reranker-v3.5", "jina-reranker-v3", "jina-reranker-m0", "jina-colbert-v2",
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
        OcrModel or VlmModel or "jina-embeddings-v4" or "jina-code-embeddings-0.5b" or "jina-code-embeddings-1.5b"
            or "jina-embeddings-v5-omni-small" or "jina-embeddings-v5-text-small" or "jina-embeddings-v5.1-omni-small" => 32768,
        ReaderModel => 524288,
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
        if (id is DeepSearchModel or OcrModel or VlmModel or ReaderModel) return ["language"];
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
