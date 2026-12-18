using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class TogetherProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleTextProvider(clients, credentials, Id, "messages"), IEmbeddingMetadataProvider, IResponsesProvider
{
    internal const string Id = "together";
    private const decimal PerMillion = 1_000_000m;

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        // Together's OpenAI-compatible stream can return usage in a separate chunk after the finish reason.
        request.StreamOptions ??= new() { IncludeUsage = true };
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            NormalizeCacheUsage(part.Usage);
            yield return part;
        }
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        NormalizeCacheUsage(result.Usage);
        return result;
    }

    private static void NormalizeCacheUsage(ChatCompletionUsage? usage)
    {
        // Some Together models report cached_tokens directly on usage, rather than in prompt_tokens_details.
        if (usage is not null && usage.PromptTokensDetails?.CachedTokens is null
            && usage.AdditionalProperties?.GetValueOrDefault("cached_tokens") is { ValueKind: JsonValueKind.Number } cached
            && cached.TryGetInt32(out var count) && count >= 0)
            (usage.PromptTokensDetails ??= new()).CachedTokens = count;
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "embeddings", NativeOptionsPayload.Build(request, Id, Json), Bearer(ApiKey()), headers, Json, ct);
        if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing Together embeddings.");
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Missing Together embedding response.");
        result.Model = String(body, "model") ?? request.Model;
        return (result, body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        IReadOnlyDictionary<string, ModelPricing>? rates = null;
        var videoModels = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Id is "deepgram/flux" or "deepgram/nova-3-en" or "deepgram/nova-3-multi" or "facebook/cwm") continue;
            if (string.Equals(model.Type, "video", StringComparison.OrdinalIgnoreCase) || DocumentedVideoModels.Contains(model.Id))
            {
                model.Type = "video";
                videoModels.Add(model.Id);
                yield return model;
                continue;
            }
            if (IsServerlessTranscriptionModel(model.Id))
            {
                model.Type = "transcription";
                model.Tags = [.. (model.Tags ?? []).Where(tag => !string.Equals(tag, "realtime", StringComparison.OrdinalIgnoreCase)), "realtime"];
                if (IsBatchModel(model.Id)) model.Tags = [.. model.Tags, "transcription-file"];
            }
            // Keep v1 discovery authoritative for routable IDs; v2 supplies only confirmed serverless prices.
            rates ??= await ServerlessRatesAsync(ct);
            if (rates.GetValueOrDefault(model.Id) is { } price)
                model.Pricing = new() { Input = price.Input, Output = price.Output, InputCacheRead = price.InputCacheRead };
            yield return model;
        }
        if (ConfiguredApiKey() is { Length: > 0 } key)
            cache.Set(VideoCatalogCacheKey(key), videoModels, TimeSpan.FromMinutes(30));
    }

    private static (string, string, string) VideoCatalogCacheKey(string key)
        => (Id, "video-catalog", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));

    internal async ValueTask<ModelPricing?> ServerlessPricingAsync(string requestedModel, string? upstreamModel, CancellationToken ct)
    {
        var rates = await ServerlessRatesAsync(ct);
        // Dedicated endpoints can report the ID of their serverless base model. Check the requested endpoint first.
        if (!rates.TryGetValue(requestedModel, out var requested)) return null;
        if (string.IsNullOrWhiteSpace(upstreamModel)) return requested;
        return rates.GetValueOrDefault(upstreamModel)
            ?? (upstreamModel.StartsWith(Id + "/", StringComparison.Ordinal) ? rates.GetValueOrDefault(upstreamModel[(Id.Length + 1)..]) : null)
            ?? requested; // The exact requested serverless endpoint is known even if the response names its underlying model.
    }

    private async Task<IReadOnlyDictionary<string, ModelPricing>> ServerlessRatesAsync(CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) return EmptyRates;
        var cacheKey = (Id, "serverless-pricing", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        if (cache.TryGetValue<IReadOnlyDictionary<string, ModelPricing>>(cacheKey, out var cached)) return cached!;

        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var rates = await FetchServerlessRatesAsync(key, lookup.Token);
            return cache.Set(cacheKey, rates, TimeSpan.FromMinutes(30));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // Discovery and inference remain usable if the optional rate card is unavailable.
            return cache.Set(cacheKey, EmptyRates, TimeSpan.FromSeconds(30));
        }
    }

    private static readonly IReadOnlyDictionary<string, ModelPricing> EmptyRates = new Dictionary<string, ModelPricing>();

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => responses.StreamResponseAsync(request, headers, ct);

    private async Task<IReadOnlyDictionary<string, ModelPricing>> FetchServerlessRatesAsync(string key, CancellationToken ct)
    {
        const string path = "/v2/supported-models?product=PRODUCT_SERVERLESS&limit=100";
        var rates = new Dictionary<string, ModelPricing>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        using var client = CreateClient();
        do
        {
            ct.ThrowIfCancellationRequested();
            var page = await NativeHttp.GetAsync<JsonElement>(client, cursor is null ? path : path + "&after=" + Uri.EscapeDataString(cursor), Bearer(key), ct);
            if (Property(page, "data") is not { ValueKind: JsonValueKind.Array } entries)
                throw new JsonException("Invalid Together serverless model catalog.");
            foreach (var item in entries.EnumerateArray())
            {
                if (!Array(Property(item, "products")).Any(product => product.ValueKind == JsonValueKind.String && product.GetString() == "PRODUCT_SERVERLESS")) continue;
                var endpoint = String(item, "serverlessEndpoint");
                if (string.IsNullOrWhiteSpace(endpoint)) endpoint = String(item, "name");
                var price = Property(item, "pricing");
                if (string.IsNullOrWhiteSpace(endpoint) || ProviderPrices.ReadPair(price, "input", "output") is not { } pair) continue;
                pair.Input /= PerMillion;
                pair.Output /= PerMillion;
                if (ProviderPrices.TokenPrice(Property(price, "cachedInput")) is >= 0 and var read)
                    pair.InputCacheRead = read / PerMillion;
                rates.TryAdd(endpoint, pair);
            }
            cursor = String(page, "next_cursor");
            if (cursor is { Length: > 0 } && !seen.Add(cursor)) throw new JsonException("Repeated Together model catalog cursor.");
        } while (!string.IsNullOrEmpty(cursor));
        return rates;
    }
}
