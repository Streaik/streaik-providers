using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MixedbreadProviderRegistration
{
    public static IServiceCollection AddMixedbread(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MixedbreadProvider.Id, "https://api.mixedbread.com/v1/");
        return services.AddProvider<MixedbreadProvider>(MixedbreadProvider.Id);
    }
}

internal sealed class MixedbreadProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider, IEmbeddingMetadataProvider, IRerankingProvider
{
    internal const string Id = "mixedbread";
    private static readonly HashSet<string> EmbeddingControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "dimensions", "encoding_format", "user" };
    private static readonly HashSet<string> RerankingControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "query", "input", "documents", "top_k", "top_n" };
    private static readonly Model[] Models =
    [
        new() { Id = "toast-1", Name = "toast-1", OwnedBy = Id, Type = "language" },
        new() { Id = "mixedbread-ai/mxbai-embed-large-v1", Name = "mixedbread-ai/mxbai-embed-large-v1", OwnedBy = Id, Type = "embedding" },
        new() { Id = "mixedbread-ai/mxbai-rerank-v4", Name = "mixedbread-ai/mxbai-rerank-v4", OwnedBy = Id, Type = "reranking" }
    ];

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var model in Models)
        {
            ct.ThrowIfCancellationRequested();
            yield return Clone(model);
        }
        await Task.CompletedTask;
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<ResponseRequest, ResponseResult>(client, "responses", request, Bearer(ApiKey()), headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<ResponseRequest, ResponseStreamPart>(client, "responses", request, Bearer(ApiKey()), headers,
            ResponseJson.Default, part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct))
            yield return part;
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = new JsonObject();
        foreach (var (name, value) in NativeMediaOptions.Read(Id, request.AdditionalProperties, EmbeddingControls))
            payload[name] = Copy(value);
        payload["model"] = request.Model;
        if (request.Dimensions is { } dimensions) payload["dimensions"] = dimensions;
        if (request.EncodingFormat is { Length: > 0 } format) payload["encoding_format"] = format;
        payload["input"] = Copy(Inputs(request.Input));

        using var client = CreateClient();
        var key = ApiKey();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "embeddings", payload, Bearer(key), headers, Json, ct);
        JsonNode? formatHint = payload["encoding_format"];
        var data = Array(Property(body, "data")).Select((item, index) => new OpenAIEmbeddingData
        {
            Object = String(item, "object") ?? "embedding",
            Index = Int(item, "index") ?? index,
            Embedding = ResolveEmbedding(Property(item, "embedding"), formatHint)
        }).ToArray();
        var usage = Property(body, "usage");
        var prompt = Int(usage, "prompt_tokens");
        var total = Int(usage, "total_tokens");
        return (new() { Object = String(body, "object") ?? "list", Model = String(body, "model") ?? request.Model, Data = data,
            Usage = new() { PromptTokens = prompt ?? total ?? 0, TotalTokens = total ?? prompt ?? 0 } },
            NativeMediaOptions.SafeResult(body, key), NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Documents?.Values is not { ValueKind: JsonValueKind.Array } documents || documents.GetArrayLength() == 0)
            throw new ProviderRequestException("Mixedbread reranking requires a non-empty documents array.");
        var payload = new JsonObject();
        if (request.ProviderOptions?.TryGetValue(Id, out var options) == true && options.ValueKind != JsonValueKind.Null)
        {
            if (options.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Mixedbread provider options must be an object.");
            foreach (var property in options.EnumerateObject())
                if (!RerankingControls.Contains(property.Name) && property.Value.ValueKind != JsonValueKind.Null)
                    payload[property.Name] = Copy(property.Value);
        }
        payload["model"] = request.Model;
        payload["query"] = request.Query;
        payload["input"] = Copy(documents);
        if (request.TopN is { } top) payload["top_k"] = top;

        using var client = CreateClient();
        var key = ApiKey();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "reranking", payload, Bearer(key), headers, Json, ct);
        var ranking = Array(Property(body, "data")).Select(item => new RerankingRanking
        {
            Index = Int(item, "index") ?? throw new JsonException("Mixedbread did not return a reranking index."),
            RelevanceScore = Property(item, "score") is { ValueKind: JsonValueKind.Number } score && score.TryGetDouble(out var value)
                ? value : throw new JsonException("Mixedbread did not return a reranking score.")
        }).ToArray();
        return new()
        {
            Ranking = ranking,
            ProviderMetadata = new() { [Id] = NativeMediaOptions.SafeResult(body, key) },
            Response = new() { Id = String(body, "id"), ModelId = String(body, "model") ?? request.Model, Timestamp = DateTime.UtcNow, Body = body,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(x => x.Value is not null)
                    .ToDictionary(x => x.Key, x => x.Value!, StringComparer.OrdinalIgnoreCase) }
        };
    }

    private static Model Clone(Model model)
        => new() { Id = model.Id, Name = model.Name, OwnedBy = model.OwnedBy, Type = model.Type };

    private static JsonElement Inputs(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(input.GetString()))
            return input;
        if (input.ValueKind == JsonValueKind.Array && input.GetArrayLength() > 0 && input.EnumerateArray().All(item =>
                item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())))
            return input;
        throw new ProviderRequestException("Mixedbread embeddings require a non-empty string or an array of non-empty strings.");
    }

    private static JsonElement ResolveEmbedding(JsonElement embedding, JsonNode? formatHint)
    {
        if (embedding.ValueKind is JsonValueKind.Array or JsonValueKind.String) return embedding;
        if (embedding.ValueKind != JsonValueKind.Object) throw new JsonException("Mixedbread did not return an embedding vector.");
        foreach (var format in Formats(formatHint))
            if (embedding.TryGetProperty(format, out var value) && value.ValueKind is JsonValueKind.Array or JsonValueKind.String)
                return value;
        foreach (var property in embedding.EnumerateObject())
            if (property.Value.ValueKind is JsonValueKind.Array or JsonValueKind.String)
                return property.Value;
        throw new JsonException("Mixedbread did not return a supported embedding encoding.");
    }

    private static IEnumerable<string> Formats(JsonNode? formatHint)
    {
        if (formatHint is JsonValue scalar && scalar.TryGetValue<string>(out var single) && !string.IsNullOrWhiteSpace(single))
            yield return single;
        else if (formatHint is JsonArray values)
            foreach (var format in values)
                if (format is JsonValue value && value.TryGetValue<string>(out var item) && !string.IsNullOrWhiteSpace(item))
                    yield return item;
        foreach (var fallback in new[] { "float", "base64", "float16", "int8", "uint8", "binary", "ubinary" }) yield return fallback;
    }

    private static int? Int(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}
