using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeHttp;

namespace Streaik.Providers;

public static class ApertisRegistration
{
    public static IServiceCollection AddApertis(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ApertisProvider.Id, "https://api.apertis.ai/");
        PublicMediaDelivery.AddClient(services, ApertisProvider.Delivery);
        return services.AddProvider<ApertisProvider>(ApertisProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class ApertisProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IMessagesProvider, IRerankingProvider
{
    internal const string Id = "apertis";
    internal const string Delivery = "apertis-delivery";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, prefix: "v1/");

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
        using var client = CreateClient();
        var root = await GetAsync<JsonElement>(client, "v1/models", Bearer(key), ct);
        var models = root.ValueKind == JsonValueKind.Array ? root : Property(root, "data");
        if (models.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Apertis model list.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var web = new List<Model>();
        foreach (var item in models.EnumerateArray())
        {
            var model = String(item, "id");
            if (string.IsNullOrWhiteSpace(model) || !seen.Add(model)) continue;
            var owner = String(item, "owned_by") ?? "Apertis";
            var name = String(item, "name") ?? model;
            var type = String(item, "type") ?? Classify(model);
            yield return new() { Id = model, Name = name, OwnedBy = owner, Type = type,
                Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description") };
            if (type == "language" && !model.EndsWith(":free", StringComparison.OrdinalIgnoreCase) && !model.EndsWith(":web", StringComparison.OrdinalIgnoreCase))
                web.Add(new() { Id = $"{model}:web", Name = $"{name} Web Search", OwnedBy = owner, Type = type });
        }
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct))
            if (seen.Add(model.Id)) yield return model;
        foreach (var model in web) if (seen.Add(model.Id)) yield return model;
    }

    private static string Classify(string model)
    {
        var name = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (name.Contains("embed")) return "embedding";
        if (name.Contains("rerank")) return "rerank";
        if (IsVeo(name)) return "video";
        if (IsImage(name)) return "image";
        if (name.Contains("whisper") || name.Contains("transcribe") || model.EndsWith("/translate", StringComparison.OrdinalIgnoreCase)) return "transcription";
        if (name.Contains("tts")) return "speech";
        return "language";
    }

    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n", "topN" };

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Query) || request.Documents?.Values.ValueKind != JsonValueKind.Array || request.TopN is <= 0)
            throw new ProviderRequestException("Apertis reranking requires a query, documents, and a positive topN when specified.");
        var documents = request.Documents.Values;
        if (documents.GetArrayLength() == 0) throw new ProviderRequestException("Apertis requires at least one document.");
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankControls);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "query", request.Query);
        body["documents"] = documents;
        if (request.TopN is { } top) NativeMediaOptions.Set(body, "top_n", top);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await PostJsonAsync(client, "v1/rerank", body, Bearer(key), headers, Json, ct);
        var results = Property(raw, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Apertis ranking results.");
        var seen = new HashSet<int>();
        var rank = results.EnumerateArray().Select(result =>
        {
            var index = Property(result, "index");
            var score = Property(result, "relevance_score");
            if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var i) || i < 0 || i >= documents.GetArrayLength() || !seen.Add(i)
                || score.ValueKind != JsonValueKind.Number || !score.TryGetSingle(out var s) || !float.IsFinite(s))
                throw new JsonException("Invalid Apertis reranking result.");
            return new RerankingRanking { Index = i, RelevanceScore = s };
        }).OrderByDescending(item => item.RelevanceScore).Take(request.TopN ?? documents.GetArrayLength()).ToArray();
        var safe = NativeMediaOptions.SafeResult(raw, key);
        return new() { Ranking = rank, ProviderMetadata = NativeMediaOptions.Metadata(Id, safe), Warnings = [],
            Response = new() { Id = String(safe, "id"), Body = safe, Timestamp = DateTime.UtcNow,
                ModelId = String(safe, "model") ?? request.Model,
                Headers = SafeResponseMetadataHeaders(upstream).ToDictionary(entry => entry.Key, entry => entry.Value ?? "") } };
    }
}
