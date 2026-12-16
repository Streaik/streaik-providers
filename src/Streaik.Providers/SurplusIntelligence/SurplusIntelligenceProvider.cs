using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.SurplusIntelligence;

public static class SurplusIntelligenceRegistration
{
    public static IServiceCollection AddSurplusIntelligence(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, SurplusIntelligenceProvider.Id, "https://api.surplusintelligence.ai/");
        PublicMediaDelivery.AddClient(services, SurplusIntelligenceProvider.Assets);
        return services.AddProvider<SurplusIntelligenceProvider>(SurplusIntelligenceProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class SurplusIntelligenceProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IMessagesProvider, IDecisionsProvider
{
    internal const string Id = "surplusintelligence";
    internal const string Assets = "surplusintelligence-assets";
    private const string DecisionPath = "v1/decisions";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, prefix: "v1/", defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, includeResponseMetadata: true,
        sanitizeResponseMetadata: true, encodeNestedMultipart: true);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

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
        foreach (var row in (await FetchCatalogAsync(ct)).EnumerateArray())
        {
            if (String(row, "id") is not { Length: > 0 } model || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            var tags = Tags(row).Concat(Tags(Property(row, "architecture"))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var price = Property(row, "pricing");
            var input = ProviderPrices.TokenPrice(Property(price, "prompt"));
            var output = ProviderPrices.TokenPrice(Property(price, "completion"));
            yield return new()
            {
                Id = model, Name = String(row, "name") ?? model, OwnedBy = String(row, "owned_by") ?? String(row, "provider") ?? "Surplus Intelligence",
                Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row),
                Type = ModelType(row, model),
                ContextWindow = Integer(row, "context_length"), MaxTokens = Integer(row, "max_completion_tokens") ?? Integer(Property(row, "top_provider"), "max_completion_tokens"),
                Tags = tags.Length == 0 ? null : tags,
                Pricing = input is not null || output is not null ? new() { Input = input ?? 0, Output = output ?? 0 } : null
            };
        }
    }

    internal async Task<string> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        _ = ApiKey();
        try
        {
            foreach (var row in (await FetchCatalogAsync(ct)).EnumerateArray())
                if (String(row, "id") == model && Property(row, "active").ValueKind != JsonValueKind.False)
                    return ModelType(row, model);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // A catalog outage shouldn't prevent direct inference with a known model ID.
        }
        return ModelType(default, model);
    }

    // Public upstream catalog, shared across credentials but not mixed with provider turn state.
    private async Task<JsonElement> FetchCatalogAsync(CancellationToken ct)
        => await cache.GetOrCreateAsync("streaik:surplusintelligence:models", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
            using var client = CreateClient();
            var body = await NativeHttp.GetAsync<JsonElement>(client, "v1/models", _ => { }, ct);
            return Property(body, "data") is { ValueKind: JsonValueKind.Array } data ? data
                : throw new JsonException("SurplusIntelligence model catalog omitted its data array.");
        });

    private static IEnumerable<string> Tags(JsonElement row)
        => new[] { "tags", "capabilities", "input_modalities", "output_modalities" }.SelectMany(name => Array(Property(row, name)))
            .Where(value => value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())).Select(value => value.GetString()!);

    private static int? Integer(JsonElement row, string name)
        => Property(row, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static bool IsJev(string model) => model.StartsWith("jev-", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("typesafe/jev", StringComparison.OrdinalIgnoreCase);

    private static string ModelType(JsonElement row, string model)
    {
        if (IsJev(model) || model.Equals("gpt-6-luna", StringComparison.OrdinalIgnoreCase)) return "decision";
        if (String(row, "type")?.Trim().ToLowerInvariant() is { Length: > 0 } type && type != "model")
            return type switch
            {
                "chat" or "text" or "llm" => "language",
                "tts" or "text-to-speech" => "speech",
                "stt" or "asr" or "speech-to-text" => "transcription",
                "embeddings" => "embedding",
                _ => type
            };
        var name = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (name.Contains("whisper") || name.Contains("transcrib")) return "transcription";
        if (name.Contains("tts") || name.Contains("speech")) return "speech";
        if (name.Contains("embed")) return "embedding";
        if (name.StartsWith("sora") || name.StartsWith("veo") || name.StartsWith("wan-") || name.StartsWith("seedance") || name.Contains("video")) return "video";
        if (name.StartsWith("flux") || name.StartsWith("dall-e") || name.StartsWith("imagen") || name.Contains("image")) return "image";
        return "language";
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        return await OpenAICompatibleDecisions.DecideAsync(client, DecisionPath, key, request, headers, ct, ValidateDecision,
            body => NativeMediaOptions.SafeResult(body, key));
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        return IsJev(request.Model)
            ? await KeyedDecisions.SendAsync(client, Id, key, request, headers, ct, jev: true)
            : await OpenAICompatibleDecisions.DecideAsync(client, DecisionPath, key, Id, request, headers, ct, ValidateDecision,
                body => NativeMediaOptions.SafeResult(body, key), sanitizeMetadata: true);
    }

    private static void ValidateDecision(OpenAIDecisionRequest request, JsonElement? rawInput)
    {
        if (request.Questions.Count > 64 || request.Questions.Any(q => q.Name?.Length > 128
            || q is OpenAIDecisionChoiceQuestion { Choices.Count: > 64 } or OpenAIDecisionScoreQuestion { Levels.Count: > 64 }))
            throw new ProviderRequestException("SurplusIntelligence decisions support at most 64 questions, choices and levels, with names up to 128 characters.");
        var body = JsonSerializer.SerializeToElement(request, DecisionRequests.Json);
        if (rawInput is { } raw)
        {
            var payload = body.EnumerateObject().ToDictionary(x => x.Name, x => x.Value);
            payload["input"] = raw;
            body = JsonSerializer.SerializeToElement(payload, DecisionRequests.Json);
        }
        KeyedDecisions.ValidateSize(body);
    }
}
