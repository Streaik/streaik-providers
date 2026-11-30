using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PredictionGuardProviderRegistration
{
    public static IServiceCollection AddPredictionGuard(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PredictionGuardProvider.Id, "https://api.predictionguard.com/");
        return services.AddProvider<PredictionGuardProvider>(PredictionGuardProvider.Id);
    }
}

internal sealed class PredictionGuardProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IEmbeddingMetadataProvider, IRerankingProvider
{
    internal const string Id = "predictionguard";
    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "query", "documents", "top_n", "topN", "stream" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var body = await FetchModelsAsync(key, ct);
        if (Property(body, "data") is not { ValueKind: JsonValueKind.Array } data)
            throw new JsonException("Prediction Guard did not return a model list.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            var capabilities = Property(item, "capabilities");
            var type = Enabled(capabilities, "chat_completion") || Enabled(capabilities, "chat_with_image") ? "language"
                : Enabled(capabilities, "embedding") ? "embedding" : Enabled(capabilities, "rerank") ? "reranking" : null;
            var model = String(item, "id");
            if (type is null || string.IsNullOrWhiteSpace(model) || !seen.Add(model)) continue;
            yield return new() { Id = model, Name = String(item, "name") ?? model, Type = type,
                OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item) };
        }
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Dimensions is not null || request.User is not null || request.EncodingFormat is not (null or "float"))
            throw new ProviderRequestException("Prediction Guard supports numeric embeddings without dimensions or user controls.");
        var count = EmbeddingCount(request.Input);
        var payload = NativeOptionsPayload.Build(request, Id, Json);
        payload.Remove("encoding_format"); // The upstream always returns numeric vectors.

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "embeddings", payload, Bearer(ApiKey()), headers, Json, ct);
        if (Property(body, "data") is not { ValueKind: JsonValueKind.Array } data || data.GetArrayLength() != count)
            throw new JsonException("Prediction Guard did not return one embedding per input.");
        var seen = new HashSet<int>();
        foreach (var item in data.EnumerateArray())
        {
            _ = ReadIndex(item, count, seen);
            if (Property(item, "embedding") is not { ValueKind: JsonValueKind.Array } vector || vector.GetArrayLength() == 0)
                throw new JsonException("Prediction Guard returned an empty or invalid embedding.");
            foreach (var value in vector.EnumerateArray()) _ = ReadNumber(value);
        }
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Missing Prediction Guard embeddings.");
        result.Model = String(body, "model") ?? request.Model;
        if (Property(body, "usage").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) result.Usage = null!;
        return (result, body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Query) || request.TopN is <= 0 || request.Documents?.Type != "text"
            || request.Documents.Values is not { ValueKind: JsonValueKind.Array } documents || documents.GetArrayLength() == 0
            || documents.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())))
            throw new ProviderRequestException("Prediction Guard requires a query, non-empty string documents, and a positive topN when supplied.");

        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields);
        payload["model"] = JsonSerializer.SerializeToElement(request.Model);
        payload["query"] = JsonSerializer.SerializeToElement(request.Query);
        payload["documents"] = documents;

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(ApiKey()), headers, Json, ct);
        if (Property(body, "results") is not { ValueKind: JsonValueKind.Array } results)
            throw new JsonException("Prediction Guard did not return reranking results.");
        var seen = new HashSet<int>();
        var ranking = results.EnumerateArray().Select(item => new RerankingRanking
        {
            Index = ReadIndex(item, documents.GetArrayLength(), seen),
            RelevanceScore = ReadNumber(Property(item, "relevance_score"))
        }).OrderByDescending(item => item.RelevanceScore);
        return new()
        {
            Ranking = (request.TopN is { } limit ? ranking.Take(limit) : ranking).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { Id = String(body, "id"), Timestamp = DateTime.UtcNow, ModelId = request.Model, Body = body,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(x => x.Value is not null)
                    .ToDictionary(x => x.Key, x => x.Value!, StringComparer.OrdinalIgnoreCase) }
        };
    }

    private static bool Enabled(JsonElement capabilities, string capability) => Property(capabilities, capability).ValueKind == JsonValueKind.True;

    private static int EmbeddingCount(JsonElement input)
    {
        static bool Tokens(JsonElement value) => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0
            && value.EnumerateArray().All(token => token.ValueKind == JsonValueKind.Number && token.TryGetInt32(out var id) && id >= 0);
        static bool Text(JsonElement value) => value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString());
        if (Text(input) || Tokens(input)) return 1;
        if (input.ValueKind == JsonValueKind.Array && input.GetArrayLength() > 0
            && (input.EnumerateArray().All(Text) || input.EnumerateArray().All(Tokens))) return input.GetArrayLength();
        throw new ProviderRequestException("Prediction Guard requires text or token input for embeddings.");
    }

    private static int ReadIndex(JsonElement item, int count, HashSet<int> seen)
        => Property(item, "index") is { ValueKind: JsonValueKind.Number } index && index.TryGetInt32(out var value)
            && value >= 0 && value < count && seen.Add(value) ? value : throw new JsonException("Expected a unique valid input index.");

    private static float ReadNumber(JsonElement item)
        => item.ValueKind == JsonValueKind.Number && item.TryGetSingle(out var value) && float.IsFinite(value)
            ? value : throw new JsonException("Expected a finite numeric value.");
}
