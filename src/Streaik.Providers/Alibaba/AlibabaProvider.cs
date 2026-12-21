using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Alibaba;

public static class AlibabaProviderRegistration
{
    public static IServiceCollection AddAlibaba(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AlibabaProvider.Id, (sp, client) =>
            client.BaseAddress = new Uri(sp.RequestSetting(AlibabaProvider.Id, "Region")?.ToLowerInvariant() switch
            {
                null or "ap-southeast-1" => "https://dashscope-intl.aliyuncs.com/",
                "cn-beijing" => "https://dashscope.aliyuncs.com/",
                "cn-hongkong" => "https://cn-hongkong.dashscope.aliyuncs.com/",
                _ => throw new ProviderRequestException("Alibaba Region must be ap-southeast-1, cn-beijing, or cn-hongkong.")
            }));
        PublicMediaDelivery.AddClient(services, AlibabaProvider.Assets);
        return services.AddProvider<AlibabaProvider>(AlibabaProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class AlibabaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, Compatible), IMessagesProvider, IResponsesProvider,
        IRerankingProvider, IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider, IStreamingSpeechProvider,
        IChatAudioRoutingProvider, ITranscriptionProvider, IDecisionsProvider
{
    internal const string Id = "alibaba";
    internal const string Assets = "alibaba-assets";
    private const string Compatible = "compatible-mode/v1/";
    private const string Multimodal = "api/v1/services/aigc/multimodal-generation/generation";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, messagesPath: "apps/anthropic/v1/messages",
        responsesPath: Compatible + "responses", defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        for (var page = 1; page <= 100; page++)
        {
            var result = await NativeHttp.GetAsync<JsonElement>(client, $"api/v1/models?language=en-US&page_no={page}&page_size=200", Bearer(key), ct);
            Check(result, key);
            var output = Property(result, "output");
            if (Property(output, "models") is not { ValueKind: JsonValueKind.Array } models)
                throw new JsonException("DashScope model catalog omitted output.models.");
            foreach (var item in models.EnumerateArray())
            {
                if (String(item, "model") is not { Length: > 0 } id || !seen.Add(id)) continue;
                var capabilities = Strings(item, "capabilities").ToHashSet(StringComparer.OrdinalIgnoreCase);
                var info = Property(item, "model_info");
                yield return new() { Id = id, Name = String(item, "name") ?? id, OwnedBy = String(item, "provider") ?? "Alibaba",
                    Description = String(item, "description"), Type = ModelType(id, capabilities), ContextWindow = Int(info, "context_window"),
                    MaxTokens = Int(info, "max_output_tokens") ?? Int(info, "reasoning_max_output_tokens"),
                    Created = DateTimeOffset.TryParseExact(String(item, "published_time"), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var published) ? published.ToUnixTimeSeconds() : null,
                    Tags = capabilities.Concat(Strings(item, "features")).Concat(Strings(item, "inference_provider")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
            }
            count += models.GetArrayLength();
            if (models.GetArrayLength() == 0 || count >= (Int(output, "total") ?? count)) yield break;
            if (Int(output, "page_no") is { } current && current != page) throw new JsonException("DashScope catalog pagination did not advance.");
        }
        throw new JsonException("DashScope catalog exceeded its page limit.");
    }

    private static string ModelType(string model, HashSet<string> tags)
        => model.Equals("qwen3-rerank", StringComparison.OrdinalIgnoreCase) ? "reranking"
        : tags.Contains("IG") || ImageModel(model) ? "image"
        : tags.Overlaps(["VG", "3D-generation"]) ? "video"
        : tags.Overlaps(["ASR", "Realtime-ASR", "Realtime-Audio-Translate"]) || IsAsr(model) ? "transcription"
        : tags.Overlaps(["TTS", "Realtime-Text-to-Speech", "Realtime-Chatting"]) || IsTts(model) ? "speech"
        : tags.Overlaps(["TR", "ME"]) || model.Contains("embedding", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!string.Equals(request.Model, "qwen3-rerank", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(request.Query)
            || request.TopN is <= 0 || request.Documents?.Values is not { ValueKind: JsonValueKind.Array } docs
            || docs.GetArrayLength() == 0 || docs.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("DashScope reranking requires qwen3-rerank, a query and one or more text documents.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Reserved("model", "query", "documents", "top_n"));
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "query", request.Query);
        NativeMediaOptions.Set(payload, "documents", docs);
        if (request.TopN is { } count) NativeMediaOptions.Set(payload, "top_n", count);
        var (raw, upstream) = await PostAsync(Compatible + "reranks", payload, headers, ct);
        var safe = Safe(raw);
        if (Property(safe, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("DashScope omitted rerank results.");
        return new() { Ranking = results.EnumerateArray().Select(item => new RerankingRanking
            { Index = item.GetProperty("index").GetInt32(), RelevanceScore = item.GetProperty("relevance_score").GetSingle() }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe), Response = new() { ModelId = request.Model, Body = safe,
                Id = String(safe, "id"), Timestamp = DateTime.UtcNow, Headers = StringHeaders(upstream) } };
    }

    private async Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostAsync(string path, object payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct, bool asynchronous = false)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var result = await NativeHttp.PostJsonAsync(client, path, payload, h =>
        {
            Bearer(key)(h);
            if (asynchronous) h.Add("X-DashScope-Async", "enable");
        }, headers, Json, ct);
        Check(result.Body, key);
        return result;
    }

    private static void Check(JsonElement raw, string key)
    {
        var code = String(raw, "code");
        if (Property(raw, "success").ValueKind == JsonValueKind.False || code is { Length: > 0 } && code is not ("200" or "Success"))
            throw new IOException(ProviderErrorText.Sanitize(String(raw, "message"), [key]) ?? "DashScope rejected the request.");
    }

    private JsonElement Safe(JsonElement raw, params string[] assets) => NativeMediaOptions.SafeMediaResult(raw, ApiKey(), assets);
    private static Dictionary<string, string> StringHeaders(Dictionary<string, string?> headers) => NativeHttp.SafeResponseMetadataHeaders(headers)
        .Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase);
    private static HashSet<string> Reserved(params string[] fields) => new(fields, StringComparer.OrdinalIgnoreCase);
    private static int? Int(JsonElement raw, string field) => Property(raw, field) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var value) ? value : null;
    private static IEnumerable<string> Strings(JsonElement raw, string field) => Property(raw, field) is { ValueKind: JsonValueKind.String } scalar
        ? [scalar.GetString()!] : MediaHttp.Array(Property(raw, field)).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!);
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
}
