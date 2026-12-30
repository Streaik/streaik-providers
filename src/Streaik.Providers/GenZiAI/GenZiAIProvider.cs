using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class GenZiAIRegistration
{
    public static IServiceCollection AddGenZiAI(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, GenZiAIProvider.Id, "https://ai.genzicorp.com/v1/");
        return services.AddProvider<GenZiAIProvider>(GenZiAIProvider.Id, "anthropic-version", "anthropic-beta", "Idempotency-Key");
    }
}

// Deliberately not CompatibleInferenceProvider: a catalog media_kind is not a result contract.
// In particular tasks/submit (kind=video) returns task_id/status but no documented terminal media shape.
internal sealed class GenZiAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider
{
    internal const string Id = "genziai";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id,
        defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true);

    protected override bool HasPublicCatalog => true;
    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        const string catalog = "genziai-public-models";
        if (cache.TryGetValue<JsonElement>(catalog, out var cached)) return cached;
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, timeout.Token);
        if (Property(root, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing GenZi AI catalog.");
        cache.Set(catalog, root, TimeSpan.FromMinutes(5));
        return root;
    }

    protected override bool IsModelAvailable(JsonElement model)
        => String(model, "status") == "active" && ReadModelType(model) is not null;

    protected override string? ReadModelType(JsonElement model) => String(Property(model, "metadata"), "media_kind") switch
    {
        "embedding" => "embedding",
        null when String(model, "modality") is null && (Property(model, "active_pricing").ValueKind == JsonValueKind.Object
            || Protocols(model).ValueKind == JsonValueKind.Array) => "language",
        _ => null
    };

    private static JsonElement Protocols(JsonElement row) => Property(row, "api_protocols") is { ValueKind: JsonValueKind.Array } protocols
        ? protocols : Property(Property(row, "metadata"), "api_protocols");

    protected override string? ReadModelDescription(JsonElement row) => String(row, "model_description_en") ?? base.ReadModelDescription(row);
    protected override int? ReadContextWindow(JsonElement row) => base.ReadContextWindow(row) ?? Limit(row, "context_limit");
    protected override int? ReadMaxTokens(JsonElement row) => Limit(row, "max_completion_tokens") ?? Limit(row, "output_limit");
    private static int? Limit(JsonElement row, string name) => Property(row, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var n) && n > 0 ? n : null;

    protected override ModelPricing? Pricing(JsonElement row)
    {
        // Only expose flat list rates. They do not establish paid/free lane or the final request debit.
        if (ReadModelType(row) == "embedding")
        {
            var metadata = Property(row, "metadata");
            return String(metadata, "media_unit") == "input_text_tokens" && ReportedProviderCost.Amount(Property(metadata, "media_rate_usd")) is { } rate
                ? new() { Input = rate, Output = 0 } : null;
        }
        var price = Property(row, "active_pricing");
        if (Property(row, "length_tiers").ValueKind == JsonValueKind.Array || Property(row, "time_tiers").ValueKind == JsonValueKind.Object
            || String(price, "currency") != "USD" || ReportedProviderCost.Amount(Property(price, "input")) is not { } input
            || ReportedProviderCost.Amount(Property(price, "output")) is not { } output) return null;
        return new() { Input = input / 1_000_000m, Output = output / 1_000_000m,
            InputCacheRead = ReportedProviderCost.Amount(Property(price, "cache_read")) / 1_000_000m };
    }

    internal async Task<string> ChatProtocolAsync(string model, CancellationToken ct)
    {
        // The provider explicitly directs Codex to Responses even for some multi-protocol catalog rows.
        if (model.Contains("-codex", StringComparison.OrdinalIgnoreCase) || model == "gpt-5.4-pro") return "Responses";
        if (model == "auto") return "ChatCompletions";
        var root = await FetchModelsAsync("", ct);
        foreach (var row in Array(Property(root, "data")))
        {
            if (String(row, "id") != model) continue;
            if (!IsModelAvailable(row) || ReadModelType(row) != "language")
                throw new ProviderRequestException("GenZi AI model is not available for chat.", 422);
            var protocols = Array(Protocols(row)).Select(p => p.GetString()).ToArray();
            if (protocols.Contains("ChatCompletions")) break;
            if (protocols.Contains("Responses")) return "Responses";
            if (protocols.Contains("Anthropic")) return "Anthropic";
            break;
        }
        // Some rows omit protocols or describe the upstream vendor dialect, not a GenZi endpoint.
        return "ChatCompletions";
    }

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request) { }
    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
}
