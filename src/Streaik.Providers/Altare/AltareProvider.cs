using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AltareRegistration
{
    public static IServiceCollection AddAltare(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, AltareProvider.Id, "https://inference.altare.global/v1/");
        return services.AddProvider<AltareProvider>(AltareProvider.Id);
    }
}

internal sealed partial class AltareProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleGatewayAudio(clients, credentials, Id, transcriptCost: HeaderCost, transcriptUsageCost: UsageCost, transcriptErrorCode: ErrorCode),
      IResponsesProvider, IRerankingProvider, IImageModelRoutingProvider
{
    internal const string Id = "altare";
    internal const string CostHeader = "x-altare-cost";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true,
        prepare: PrepareText, observe: ObserveText, errorCode: ErrorCode);

    protected override Action<object, HttpResponseMessage> ObserveTextResponse => ObserveText;
    protected override Func<JsonElement, string?> NativeErrorCode => ErrorCode;

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    private static void PrepareText(string path, Dictionary<string, JsonElement> body)
    {
        if (path != "responses") return;
        if (body.GetValueOrDefault("store").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False)
            || body.GetValueOrDefault("background").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False)
            || body.GetValueOrDefault("previous_response_id").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || body.GetValueOrDefault("conversation").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ProviderRequestException("Altare Responses are stateless. Send the full input without storage, background mode or a conversation reference.", 422);
        body.Remove("background");
        body.Remove("previous_response_id");
        body.Remove("conversation");
        NativeMediaOptions.Set(body, "store", false);
    }

    internal static decimal? UsageCost(JsonElement body) => ReportedProviderCost.Amount(Property(Property(body, "usage"), "cost"));
    internal static decimal? Cost(JsonElement body, IReadOnlyDictionary<string, string?>? headers) => UsageCost(body) ?? HeaderCost(headers?.GetValueOrDefault(CostHeader));
    internal static decimal? HeaderCost(IReadOnlyDictionary<string, string?> headers) => HeaderCost(headers.GetValueOrDefault(CostHeader));
    internal static decimal? HeaderCost(HttpResponseMessage response) => HeaderCost(Header(response, CostHeader));
    private static decimal? HeaderCost(string? value)
        => decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cost) && cost >= 0 ? cost : null;
    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()
            : response.Content.Headers.TryGetValues(name, out values) ? values.FirstOrDefault() : null;
    private static string? ErrorCode(JsonElement body) => String(Property(body, "error"), "code") ?? String(body, "code");

    private static void ObserveText(object value, HttpResponseMessage response)
    {
        switch (value)
        {
            case ChatCompletion chat:
                chat.MetadataExtensions = ReportedProviderCost.Attach(chat.MetadataExtensions,
                    ReportedProviderCost.Amount(chat.Usage?.AdditionalProperties?.GetValueOrDefault("cost") ?? default) ?? HeaderCost(response));
                break;
            case ChatCompletionUpdate { Usage: { } usage } chunk:
                chunk.AdditionalProperties = ReportedProviderCost.Chat(chunk.AdditionalProperties,
                    ReportedProviderCost.Amount(usage.AdditionalProperties?.GetValueOrDefault("cost") ?? default) ?? HeaderCost(response));
                break;
            case ResponseResult result: AttachResponseCost(result, response); break;
            case ResponseCompleted { Response: { } result }: AttachResponseCost(result, response); break;
            case ResponseIncompleteEvent { Response: { } result }: AttachResponseCost(result, response); break;
            case ResponseFailed { Response: { } result }: AttachResponseCost(result, response); break;
        }
    }

    private static void AttachResponseCost(ResponseResult result, HttpResponseMessage response)
    {
        var amount = result.Usage is JsonElement raw ? ReportedProviderCost.Amount(Property(raw, "cost"))
            : ReportedProviderCost.Amount(result.NormalizedUsage?.AdditionalProperties?.GetValueOrDefault("cost") ?? default);
        if ((amount ?? HeaderCost(response)) is { } cost)
        {
            var existing = result.Metadata?.GetValueOrDefault("gateway");
            (result.Metadata ??= new())["gateway"] = ReportedProviderCost.Gateway(JsonSerializer.SerializeToElement(existing, Json), cost);
        }
    }

    protected override Dictionary<string, string?> EmbeddingResponseHeaders(Dictionary<string, string?> headers)
    {
        var safe = base.EmbeddingResponseHeaders(headers);
        if (headers.TryGetValue(CostHeader, out var cost)) safe[CostHeader] = cost;
        return safe;
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() is 0 or > 1000
            || Array(documents).Any(d => d.ValueKind != JsonValueKind.String && String(d, "text") is null))
            throw new ProviderRequestException("Altare reranking requires 1–1,000 strings or text objects.");
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "query", "documents", "top_n" });
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "query", request.Query);
        body["documents"] = documents;
        if (request.TopN is { } top) NativeMediaOptions.Set(body, "top_n", top);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", body, Bearer(key), headers, Json, ct, errorCode: ErrorCode);
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing Altare reranking results.");
        var safe = NativeMediaOptions.SafeResult(raw, key);
        return new()
        {
            Ranking = Array(results).Select(row => new RerankingRanking { Index = Property(row, "index").GetInt32(),
                RelevanceScore = Property(row, "relevance_score").GetDouble() }).ToArray(),
            ProviderMetadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, safe), Cost(raw, upstream)),
            Response = new() { ModelId = String(safe, "model") ?? request.Model, Id = String(safe, "id"), Body = safe, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!) }
        };
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        body.Remove("output_format");
        body.Remove("partial_images");
        body.Remove("stream");
        if (request.ResponseFormat is not (null or "b64_json")) throw new ProviderRequestException("Altare images are available as b64_json only.", 422);
        NativeMediaOptions.Set(body, "response_format", "b64_json");
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "images/generations", body, Bearer(key), headers, Json, ct, errorCode: ErrorCode);
        var result = CompatibleImageGeneration.ReadInlineResult(NativeMediaOptions.SafeResult(raw, key), Id, "jpeg");
        var metadata = result.AdditionalProperties!["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>(Json);
        result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(ReportedProviderCost.Attach(metadata, Cost(raw, upstream)), Json);
        var imageHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!, StringComparer.OrdinalIgnoreCase);
        if (HeaderCost(upstream) is { } amount) imageHeaders[CostHeader] = amount.ToString(CultureInfo.InvariantCulture);
        return ImageProviderUsage.Capture(result, metadata?.GetValueOrDefault(Id) ?? default, imageHeaders, Property(raw, "usage"));
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Altare supports image generation, not image editing.", 422);

    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        if (SpeechVoice(request.Model) is { } selected)
        {
            NativeMediaOptions.Set(body, "model", selected.Model);
            NativeMediaOptions.Set(body, "voice", selected.Voice);
        }
    }

    public override async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.StreamFormat is not (null or "" or "audio")) throw new ProviderRequestException("Altare returns binary speech audio.", 422);
        if (request.Model.Contains('/')) _ = await ResolveModelTypeAsync(request.Model, ct);
        using var upstream = await base.SpeakAsync(request, headers, ct);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        var cost = HeaderCost(upstream);
        if (cost is { } amount) responseHeaders[CostHeader] = amount.ToString(CultureInfo.InvariantCulture);
        var metadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, new { headers = responseHeaders }), cost);
        var content = upstream.Content;
        upstream.Content = null;
        return new SpeechProviderResponse(content, metadata) { StatusCode = upstream.StatusCode, ResponseHeaders = responseHeaders };
    }
}
