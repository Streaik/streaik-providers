using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.CARouter;

public interface ICARouterOperations
{
    Task<JsonElement> CountTokensAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
}

public static class CARouterRegistration
{
    public static IServiceCollection AddCARouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CARouterProvider.Id, "https://carouter.ai/v1/");
        services.AddScoped<ICARouterOperations>(sp => sp.GetRequiredService<CARouterProvider>());
        return services.AddProvider<CARouterProvider>(CARouterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class CARouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider, ICARouterOperations,
      IDecisionsProvider, IRerankingProvider
{
    internal const string Id = "carouter";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, observe: ObserveCost, observeComment: ObserveComment);
    private readonly DecisionsEndpoint _decisions = new(clients, credentials);
    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public async Task<JsonElement> CountTokensAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, MessagesJson.Default, mediaOptions: true);
        payload.Remove("stream");
        payload.Remove("max_tokens");
        var outbound = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        outbound.TryAdd("anthropic-version", "2023-06-01");
        using var client = CreateClient();
        return (await NativeHttp.PostJsonAsync(client, "messages/count_tokens", payload, ChatAuth(), outbound, MessagesJson.Default, ct)).Body;
    }

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _decisions.DecideAsync(request, headers, ct);

    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _decisions.DecideAsync(request, headers, ct);

    private sealed class DecisionsEndpoint(IHttpClientFactory factory, IProviderCredentials keys) : CompatibleSystemOne(factory, keys, Id)
    {
        protected override string DecisionPath => "decisions";
        protected override int QuestionLimit => 32;
        protected override Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(HttpClient client,
            JsonElement payload, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => NativeHttp.PostJsonAsync(client, DecisionPath, payload, NativeHttp.Bearer(key), headers, WireJson, ct,
                errorCode: body => MediaHttp.String(MediaHttp.Property(body, "error"), "code"));
        protected override bool AdditionalResponseHeader(string name) => name.Equals(CostHeader, StringComparison.OrdinalIgnoreCase)
            || name.Equals("x-carouter-request-id", StringComparison.OrdinalIgnoreCase) || base.AdditionalResponseHeader(name);
        protected override decimal? ResponseCost(JsonElement body, Dictionary<string, string?> headers) => BilledCost(body, headers);
    }

    // The catalog prices are CAD, not USD rate cards. Only report actual request charges.
    protected override IEnumerable<string?> ReadModelTypes(JsonElement model)
    {
        var id = String(model, "id") ?? "";
        var name = id[(id.LastIndexOf('/') + 1)..].ToLowerInvariant().Split(':')[0];
        return ReadModelType(model)?.ToLowerInvariant() switch
        {
            "decision" or "decisions" or "systemone" => ["decision"],
            "reranking" or "rerank" or "reranker" => ["reranking"],
            "embedding" or "embeddings" => ["embedding"],
            "language" or "chat" or "text" => ["language"],
            null or "" or "model" or "llm" => name switch
            {
                "kev-4b" or "pplx-decider-flash-v1.3" => ["decision"],
                "timestral-123m" or "qwen3guard-gen-0.6b" or "carouter-ner-multilingual" => [],
                _ when name.Contains("rerank") => ["reranking"],
                _ when name.Contains("embed") || name is "bge-m3" or "bge-multilingual-gemma2" => ["embedding"],
                _ => ["language"]
            },
            _ => []
        };
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var values = request.Documents?.Values ?? default;
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0 || request.TopN is <= 0 || string.IsNullOrWhiteSpace(request.Query))
            throw new ProviderRequestException("CARouter reranking requires a query, documents, and a positive topN when supplied.");

        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "query", request.Query);
        NativeMediaOptions.Set(payload, "documents", Array(values).Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText()).ToArray());
        if (request.TopN is { } top) NativeMediaOptions.Set(payload, "top_n", top);

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(ApiKey()), headers, Json, ct);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        var results = Property(body, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("Missing CARouter reranking results.");
        var ranking = Array(results).Select(item => new RerankingRanking
        {
            Index = item.GetProperty("index").GetInt32(), RelevanceScore = item.GetProperty("relevance_score").GetDouble()
        }).OrderByDescending(item => item.RelevanceScore).Take(request.TopN ?? int.MaxValue).ToArray();
        var metadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, body), BilledCost(body, upstream));
        return new()
        {
            Ranking = ranking, ProviderMetadata = metadata,
            Warnings = string.Equals(request.Documents!.Type, "text", StringComparison.OrdinalIgnoreCase) ? []
                : [new { type = "unsupported", feature = "documents.type", details = "Documents are forwarded as strings." }],
            Response = new() { Body = body, Id = String(body, "id"), ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = responseHeaders.ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) }
        };
    }
}
