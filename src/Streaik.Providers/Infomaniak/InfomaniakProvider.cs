using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Infomaniak;

public static class InfomaniakProviderRegistration
{
    public static IServiceCollection AddInfomaniak(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, InfomaniakProvider.Id, "https://api.infomaniak.com/");
        return services.AddProvider<InfomaniakProvider>(InfomaniakProvider.Id);
    }
}

internal sealed partial class InfomaniakProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IEmbeddingMetadataProvider, IRerankingProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider, ITranscriptionProvider
{
    internal const string Id = "infomaniak";
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "query", "documents", "top_n", "topN" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var row in ModelsAsync(client, key, ct))
        {
            var id = String(row, "name");
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            var created = DateTimeOffset.TryParse(String(row, "last_updated_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp)
                ? timestamp.ToUnixTimeSeconds() : ProviderModelJson.ReadCreated(row);
            yield return new() { Id = id, Name = String(row, "display_name") ?? id, OwnedBy = "Infomaniak", Type = ModelType(id, row),
                Created = created, Description = String(row, "description") };
        }
    }

    private static async IAsyncEnumerable<JsonElement> ModelsAsync(HttpClient client, string key, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await NativeHttp.GetAsync<JsonElement>(client, "1/ai/models", Bearer(key), ct);
        if (Property(result, "data") is not { ValueKind: JsonValueKind.Array } rows)
            throw new JsonException("Infomaniak model discovery must contain a data array.");
        foreach (var row in rows.EnumerateArray()) yield return row;
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        if (ModelType(model) == "image") return true;
        // Known non-image model types do not need discovery; unclassified IDs may be image aliases.
        if (ModelType(model) != "language" || string.IsNullOrWhiteSpace(ConfiguredApiKey())) return false;
        using var client = CreateClient();
        await foreach (var row in ModelsAsync(client, ApiKey(), ct))
            if (string.Equals(String(row, "name"), model, StringComparison.OrdinalIgnoreCase)) return ModelType(model, row) == "image";
        return false;
    }

    private static string ModelType(string model, JsonElement row = default)
    {
        var kind = String(row, "type")?.ToLowerInvariant();
        if (kind is "image" or "image_generation" or "text-to-image" || IsPhotoMaker(model)
            || model.Contains("flux", StringComparison.OrdinalIgnoreCase) || model.Contains("diffusion", StringComparison.OrdinalIgnoreCase)
            || model.StartsWith("sdxl", StringComparison.OrdinalIgnoreCase)) return "image";
        if (kind is "transcription" or "speech-to-text" || model.Contains("whisper", StringComparison.OrdinalIgnoreCase)) return "transcription";
        if (kind is "embedding" or "embeddings" or "text-embedding") return "embedding";
        if (kind is "rerank" or "reranking" || model.Contains("rerank", StringComparison.OrdinalIgnoreCase)) return "reranking";
        return "language";
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var product = await ProductAsync(client, key, ct);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, $"2/ai/{product}/openai/v1/chat/completions",
            ChatPayload(request, false), Bearer(key), headers, Json, ct);
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var product = await ProductAsync(client, key, ct);
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ChatCompletionUpdate>(client, $"2/ai/{product}/openai/v1/chat/completions",
            ChatPayload(request, true), Bearer(key), headers, Json, part => part.AdditionalProperties?.ContainsKey("error") == true, ct))
            yield return part;
    }

    private Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        PrepareCompatibleRequest(request);
        var fields = NativeOptionsPayload.Build(request, Id, Json, stream);
        if (fields.TryGetValue("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() == 0)
            fields.Remove("tools");
        return fields;
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var product = await ProductAsync(client, key, ct);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, $"2/ai/{product}/openai/v1/embeddings",
            NativeOptionsPayload.Build(request, Id, Json), Bearer(key), headers, Json, ct);
        if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Infomaniak did not return embeddings.");
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Missing Infomaniak embedding response.");
        result.Model = String(body, "model") ?? request.Model;
        return (result, body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Query) || request.Documents?.Values.ValueKind != JsonValueKind.Array)
            throw new ProviderRequestException("Infomaniak reranking requires a query and a document array.");
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankControls);
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "query", request.Query);
        NativeMediaOptions.Set(fields, "documents", request.Documents.Values);
        if (request.TopN is { } top) NativeMediaOptions.Set(fields, "top_n", top);
        var key = ApiKey();
        using var client = CreateClient();
        var product = await ProductAsync(client, key, ct);
        using var response = await SendAsync(client, HttpMethod.Post, $"2/ai/{product}/cohere/v2/rerank", JsonContent.Create(fields, options: Json), "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (Property(body, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Infomaniak returned no rerank results array.");
        var raw = NativeMediaOptions.SafeResult(body, key);
        return new() { Ranking = results.EnumerateArray().Select(row => new RerankingRanking
            { Index = row.GetProperty("index").GetInt32(), RelevanceScore = row.GetProperty("relevance_score").GetDouble() }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { ModelId = request.Model, Id = String(raw, "id"), Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(response), Body = raw } };
    }

    private static async Task<int> ProductAsync(HttpClient client, string key, CancellationToken ct)
    {
        // Discover with the same credential as the operation. No shared product cache across tenants.
        var root = await NativeHttp.GetAsync<JsonElement>(client, "1/ai", Bearer(key), ct);
        if (!string.Equals(String(root, "result"), "success", StringComparison.OrdinalIgnoreCase)
            || Property(root, "data") is not { ValueKind: JsonValueKind.Array } products)
            throw new JsonException("Infomaniak returned an invalid product list.");
        foreach (var product in products.EnumerateArray())
            if (string.Equals(String(product, "status"), "ok", StringComparison.OrdinalIgnoreCase)
                && ProviderModelJson.ReadInt32(product, "product_id") is > 0 and var id) return id;
        throw new ProviderRequestException("No active Infomaniak AI product is available for this credential.", 403);
    }
}
