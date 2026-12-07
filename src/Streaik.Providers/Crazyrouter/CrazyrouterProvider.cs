using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CrazyrouterProviderRegistration
{
    public static IServiceCollection AddCrazyrouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CrazyrouterProvider.Id, "https://api.crazyrouter.com/v1/");
        PublicMediaDelivery.AddClient(services, CrazyrouterProvider.Assets);
        return services.AddProvider<CrazyrouterProvider>(CrazyrouterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class CrazyrouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider, IChatAudioRoutingProvider, ISpeechProvider, IRerankingProvider
{
    internal const string Id = "crazyrouter";
    internal const string Assets = "crazyrouter-assets";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id);
    private static readonly (string Id, string Name, string Type, string Description)[] StaticModels =
    [
        ("suno", "Suno Generate Song", "speech", "Generate songs in inspiration mode, custom mode, and continuation mode with singer styles."),
        ("text-embedding-3-large", "Text Embedding 3 Large", "embedding", "High accuracy, recommended for production."),
        ("text-embedding-3-small", "Text Embedding 3 Small", "embedding", "Cost-effective embedding model."),
        ("text-embedding-ada-002", "Text Embedding Ada 002", "embedding", "Classic embedding model.")
    ];

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var raw = await FetchModelsAsync(key, ct);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Array(Property(raw, "data")))
        {
            var id = String(item, "id");
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            var entry = StaticModels.FirstOrDefault(model => model.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            yield return new() { Id = id, Name = String(item, "name") ?? entry.Name ?? id,
                Type = ModelType(id, item), OwnedBy = String(item, "owned_by") ?? "Crazyrouter",
                Description = String(item, "description") ?? entry.Description, Created = ProviderModelJson.ReadCreated(item) };
        }
        foreach (var (id, name, type, description) in StaticModels)
            if (seen.Add(id)) yield return new() { Id = id, Name = name, Type = type, Description = description, OwnedBy = "Crazyrouter" };
    }

    private static string ModelType(string id, JsonElement item)
    {
        var types = Array(Property(item, "supported_endpoint_types")).Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (types.Contains("image-generation") || LooksLikeImage(id)) return "image";
        if (types.Contains("audio-speech") || types.Contains("speech") || LooksLikeSpeech(id)) return "speech";
        if (types.Contains("embeddings") || id.Contains("embedding", StringComparison.OrdinalIgnoreCase)) return "embedding";
        if (types.Contains("rerank") || id.Contains("rerank", StringComparison.OrdinalIgnoreCase)) return "reranking";
        return "language";
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        if (LooksLikeImage(model)) return true;
        if (LooksLikeSpeech(model) || string.IsNullOrWhiteSpace(ConfiguredApiKey())) return false;
        try
        {
            var catalog = await FetchModelsAsync(ApiKey(), ct);
            return Array(Property(catalog, "data")).Any(item => String(item, "id") == model && ModelType(model, item) == "image");
        }
        catch (HttpRequestException) { return false; } // Model discovery is not required to complete a text request.
    }

    private static bool LooksLikeImage(string model) => model.Split('/').Last().ToLowerInvariant() is var id
        && (id.StartsWith("dall-e") || id.StartsWith("gpt-image") || id.StartsWith("imagen") || id.StartsWith("flux") || id.Contains("midjourney"));
    private static bool LooksLikeSpeech(string model) => model.Split('/').Last().ToLowerInvariant() is var id
        && (id == "suno" || id.StartsWith("tts-") || id.EndsWith("-tts"));
    public bool IsSpeechModel(string model) => LooksLikeSpeech(model);
    public bool IsTranscriptionModel(string model) => false;

    private string ApiKey() => ConfiguredApiKey() is { Length: > 0 } key && !string.IsNullOrWhiteSpace(key) ? key : throw new ProviderCredentialException(Id);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body)
        => NativeMediaOptions.SafeResult(body, ApiKey());

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Query) || request.Documents?.Values is not { ValueKind: JsonValueKind.Array } values
            || values.GetArrayLength() is < 1 or > 100 || request.TopN is <= 0)
            throw new ProviderRequestException("Crazyrouter reranking needs a query, 1–100 documents, and a positive topN when supplied.");
        var docs = values.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String ? value.GetString()!
            : String(value, "text") ?? throw new ProviderRequestException("Crazyrouter reranking requires strings or objects with a text field.")).ToArray();
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "query", "documents", "top_n" });
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "query", request.Query);
        NativeMediaOptions.Set(payload, "documents", docs);
        if (request.TopN is { } top) NativeMediaOptions.Set(payload, "top_n", top);
        var key = ApiKey();
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, NativeHttp.Bearer(key), headers, Json, ct);
        var raw = NativeMediaOptions.SafeResult(body, key);
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing Crazyrouter ranking results.");
        return new()
        {
            Ranking = results.EnumerateArray().Select(item => Property(item, "index") is { ValueKind: JsonValueKind.Number } index
                && index.TryGetInt32(out var i) && i >= 0 && i < docs.Length
                && Property(item, "relevance_score") is { ValueKind: JsonValueKind.Number } score && score.TryGetSingle(out var relevance) && float.IsFinite(relevance)
                ? new RerankingRanking { Index = i, RelevanceScore = relevance } : throw new JsonException("Invalid Crazyrouter ranking entry.")).ToList(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Warnings = [], Response = new()
            { Id = String(raw, "id"), ModelId = request.Model, Timestamp = DateTime.UtcNow, Body = raw,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(pair => pair.Value is not null)
                    .ToDictionary(pair => pair.Key, pair => pair.Value!.Replace(key, "[redacted]", StringComparison.Ordinal)) }
        };
    }
}
