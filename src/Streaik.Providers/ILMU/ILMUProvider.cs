using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.ILMU;

public static class ILMURegistration
{
    public static IServiceCollection AddILMU(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ILMUProvider.Id, "https://api.ilmu.ai/v1/");
        return services.AddProvider<ILMUProvider>(ILMUProvider.Id);
    }
}

internal sealed partial class ILMUProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IRerankingProvider,
      ISpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "ilmu";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "query", "documents", "top_n", "stream" };

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => SafeResult(body, ApiKey());

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var body = await FetchModelsAsync(ApiKey(), ct);
        foreach (var row in Array(Property(body, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } model || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            yield return new() { Id = model, Name = String(row, "name") ?? model, OwnedBy = String(row, "owned_by") ?? "ILMU",
                Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row),
                Type = String(row, "type") is { } type and not ("model" or "other") ? type : ModelType(model),
                ContextWindow = ProviderModelJson.ReadInt32(row, "context_length"),
                MaxTokens = ProviderModelJson.ReadInt32(row, "max_completion_tokens") ?? ProviderModelJson.ReadInt32(row, "max_tokens") };
        }
    }

    private string ModelType(string model) => IsTranscriptionModel(model) ? "transcription" : IsSpeechModel(model) ? "speech"
        : model.Contains("rerank", StringComparison.OrdinalIgnoreCase) ? "reranking"
        : model.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Query) || request.TopN is <= 0
            || request.Documents?.Values is not { ValueKind: JsonValueKind.Array } documents || documents.GetArrayLength() == 0
            || documents.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("ILMU reranking requires a query, a non-empty array of text documents, and a positive topN when supplied.");
        var payload = ReadScoped(Id, request.ProviderOptions, RerankControls);
        Set(payload, "model", request.Model);
        Set(payload, "query", request.Query);
        payload["documents"] = documents;
        if (request.TopN is { } top) Set(payload, "top_n", top);

        var key = ApiKey();
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(key), headers, Json, ct);
        if (Property(body, "results") is not { ValueKind: JsonValueKind.Array } rows)
            throw new JsonException("ILMU returned no reranking results.");
        var ranking = rows.EnumerateArray().Select(row =>
        {
            var index = ProviderModelJson.ReadInt32(row, "index");
            var score = Number(row, "relevance_score") ?? Number(row, "relevanceScore") ?? Number(row, "score");
            if (index is null or < 0 || index >= documents.GetArrayLength() || score is null || !float.IsFinite((float)score.Value))
                throw new JsonException("ILMU returned an invalid reranking result.");
            return new RerankingRanking { Index = index.Value, RelevanceScore = (float)score.Value };
        }).OrderByDescending(row => row.RelevanceScore).Take(request.TopN ?? int.MaxValue).ToArray();
        var safe = SafeResult(body, key);
        var responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in NativeHttp.SafeResponseMetadataHeaders(upstream))
            if (value is not null) responseHeaders.Add(name, value);
        return new() { Ranking = ranking, ProviderMetadata = Metadata(Id, safe), Response = new() { Id = String(safe, "id"),
            ModelId = String(safe, "model") ?? request.Model, Body = safe, Timestamp = DateTime.UtcNow,
            Headers = responseHeaders } };
    }

    private static double? Number(JsonElement value, string name) => Property(value, name) switch
    {
        { ValueKind: JsonValueKind.Number } number when number.TryGetDouble(out var result) => result,
        { ValueKind: JsonValueKind.String } text when double.TryParse(text.GetString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var result) => result,
        _ => null
    };
}
