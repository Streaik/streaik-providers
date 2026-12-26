using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class InferenceAPIsRegistration
{
    public static IServiceCollection AddInferenceAPIs(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, InferenceAPIsProvider.Id, "https://api.inferenceapis.com/v1/");
        return services.AddProvider<InferenceAPIsProvider>(InferenceAPIsProvider.Id);
    }
}

internal sealed partial class InferenceAPIsProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleGatewayAudio(clients, credentials, Id, transcriptFields: PrepareTranscript, transcriptCost: HeaderCost, transcriptErrorCode: ErrorCode),
      IResponsesProvider, IMessagesProvider, IRerankingProvider
{
    internal const string Id = "inferenceapis";
    private const string CostHeader = "X-Cost-USD";
    private const string CharactersHeader = "X-Usage-Characters";
    private readonly IMemoryCache modelCache = cache;
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true, prepare: PrepareText, observe: ObserveText, errorCode: ErrorCode);

    protected override Action<object, HttpResponseMessage> ObserveTextResponse => ObserveText;
    protected override Func<JsonElement, string?> NativeErrorCode => ErrorCode;

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        decimal? cost = null;
        await foreach (var part in text.StreamMessageAsync(request, headers, ct))
        {
            var metadata = part.Type == "message_start" ? part.Message?.Metadata : part.Metadata;
            cost = ReportedProviderCost.Amount(Property(metadata?.GetValueOrDefault("gateway") ?? default, "cost")) ?? cost;
            if (part.Type == "message_stop") part.Metadata = ReportedProviderCost.Attach(part.Metadata, cost);
            yield return part;
        }
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        var body = base.ChatPayload(request, stream);
        Stateless(body);
        return body;
    }

    private static void PrepareText(string path, Dictionary<string, JsonElement> body)
    {
        if (path == "responses") Stateless(body);
    }

    private static void Stateless(Dictionary<string, JsonElement> body)
    {
        if (body.GetValueOrDefault("store").ValueKind == JsonValueKind.True || body.GetValueOrDefault("background").ValueKind == JsonValueKind.True
            || body.GetValueOrDefault("previous_response_id").ValueKind == JsonValueKind.String
            || body.GetValueOrDefault("conversation").ValueKind is JsonValueKind.String or JsonValueKind.Object)
            throw new ProviderRequestException("Inference APIs is stateless. Send the full conversation without storage, background mode or a conversation reference.", 422);
        body.Remove("store");
        body.Remove("background");
        body.Remove("previous_response_id");
        body.Remove("conversation");
    }

    internal static string? ErrorCode(JsonElement body) => String(Property(body, "error"), "code") ?? String(body, "code") ?? String(body, "error");

    internal static decimal? HeaderCost(HttpResponseMessage response) => ParseCost(Header(response, CostHeader));
    internal static decimal? Cost(JsonElement body, IReadOnlyDictionary<string, string?>? headers)
        => ReportedProviderCost.Amount(Property(Property(body, "usage"), "cost")) ?? ParseCost(headers?.GetValueOrDefault(CostHeader));

    internal static Dictionary<string, string?> PublicHeaders(Dictionary<string, string?> headers) => NativeHttp.SafeResponseMetadataHeaders(headers);

    private static decimal? ParseCost(string? value)
        => decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cost) && cost >= 0 ? cost : null;

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()
            : response.Content.Headers.TryGetValues(name, out values) ? values.FirstOrDefault() : null;

    private static decimal? Cost(Dictionary<string, JsonElement>? usage, HttpResponseMessage response)
        => ReportedProviderCost.Amount(usage?.GetValueOrDefault("cost") ?? default) ?? HeaderCost(response);

    private static void ObserveText(object value, HttpResponseMessage response)
    {
        switch (value)
        {
            case ChatCompletion chat:
                chat.MetadataExtensions = ReportedProviderCost.Attach(chat.MetadataExtensions, Cost(chat.Usage?.AdditionalProperties, response));
                break;
            case ChatCompletionUpdate { Usage: { } usage } chunk:
                chunk.AdditionalProperties = ReportedProviderCost.Chat(chunk.AdditionalProperties, Cost(usage.AdditionalProperties, response));
                break;
            case ResponseResult result:
                AttachResponseCost(result, response);
                break;
            case ResponseCompleted { Response: { } result }:
                AttachResponseCost(result, response);
                break;
            case ResponseIncompleteEvent { Response: { } result }:
                AttachResponseCost(result, response);
                break;
            case ResponseFailed { Response: { } result }:
                AttachResponseCost(result, response);
                break;
            case MessagesResponse message:
                message.Metadata = ReportedProviderCost.Attach(message.Metadata, Cost(message.Usage?.AdditionalProperties, response));
                break;
            case MessageStreamPart { Type: "message_start", Message: { } start }:
                start.Metadata = ReportedProviderCost.Attach(start.Metadata, Cost(start.Usage?.AdditionalProperties, response));
                break;
            case MessageStreamPart { Type: "message_delta" } part:
                part.Metadata = ReportedProviderCost.Attach(part.Metadata, Cost(part.Usage?.AdditionalProperties, response));
                break;
        }
    }

    private static void AttachResponseCost(ResponseResult result, HttpResponseMessage response)
    {
        var amount = result.Usage is JsonElement raw ? ReportedProviderCost.Amount(Property(raw, "cost")) ?? HeaderCost(response)
            : Cost(result.NormalizedUsage?.AdditionalProperties, response);
        if (amount is { } cost) (result.Metadata ??= new())["gateway"] = ReportedProviderCost.Gateway(default, cost);
    }

    // Gateway consumes the cost header internally and never forwards it or the upstream balance/spend headers.
    protected override Dictionary<string, string?> EmbeddingResponseHeaders(Dictionary<string, string?> headers)
    {
        var result = base.EmbeddingResponseHeaders(headers);
        if (headers.TryGetValue(CostHeader, out var cost)) result[CostHeader] = cost;
        return result;
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() is 0 or > 1000
            || documents.EnumerateArray().Any(item => item.ValueKind is not (JsonValueKind.String or JsonValueKind.Object)))
            throw new ProviderRequestException("Reranking requires 1–1,000 text or object documents.");
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "query", "documents", "top_n" });
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "query", request.Query);
        body["documents"] = documents;
        if (request.TopN is { } top) NativeMediaOptions.Set(body, "top_n", top);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", body, Bearer(key), headers, Json, ct, errorCode: ErrorCode);
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing reranking results.");
        var ranking = results.EnumerateArray().Select(row => new RerankingRanking
        {
            Index = Property(row, "index").GetInt32(), RelevanceScore = Property(row, "relevance_score").GetSingle()
        }).ToArray();
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var cost = Cost(raw, upstream) ?? await EstimateAsync(request.Model, "USD per 1M tokens", Integer(Property(raw, "usage"), "total_tokens"), 1_000_000m, ct);
        return new() { Ranking = ranking, ProviderMetadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, safe), cost),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = String(raw, "model") ?? request.Model, Body = safe,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!) } };
    }

    public override async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.StreamFormat is not (null or "" or "audio")) throw new ProviderRequestException("Inference APIs returns a complete audio file.", 422);
        using var upstream = await base.SpeakAsync(request, headers, ct);
        if (upstream.Content.Headers.ContentType?.MediaType is not { } mime
            || !(mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || mime == "application/octet-stream") || upstream.Content.Headers.ContentLength == 0)
            throw new IOException("Inference APIs did not return audio.");
        int? characters = int.TryParse(Header(upstream, CharactersHeader), NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count >= 0 ? count : null;
        var cost = HeaderCost(upstream) ?? await EstimateAsync(request.Model, "USD per 1M characters", characters, 1_000_000m, ct);
        var content = upstream.Content;
        upstream.Content = null;
        return new SpeechProviderResponse(content, ReportedProviderCost.Attach(characters is { } n
            ? NativeMediaOptions.Metadata(Id, new { usage = new { input_characters = n } }) : null, cost));
    }

    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        body.Remove("stream");
        body.Remove("instructions");
        if (SpeechVoice(request.Model) is { } select)
        {
            NativeMediaOptions.Set(body, "model", select.Model);
            NativeMediaOptions.Set(body, "voice", select.Voice);
        }
    }

    private static void PrepareTranscript(Dictionary<string, JsonElement> fields)
    {
        if (fields.Remove("timestamp_granularities", out var granularity)) fields.TryAdd("timestamp_granularities[]", granularity);
        if (fields.ContainsKey("timestamp_granularities[]")) fields.TryAdd("response_format", JsonSerializer.SerializeToElement("verbose_json"));
    }

    private static int? Integer(JsonElement row, string name)
        => Property(row, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var result) && result >= 0 ? result : null;
}
