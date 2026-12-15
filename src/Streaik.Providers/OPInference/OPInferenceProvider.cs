using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class OPInferenceRegistration
{
    public static IServiceCollection AddOPInference(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OPInferenceProvider.Id, "https://api.opinference.com/v1/");
        return services.AddProvider<OPInferenceProvider>(OPInferenceProvider.Id);
    }
}

internal sealed class OPInferenceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "")
{
    internal const string Id = "opinference";
    // These affect inference, not routing, credentials, or the gateway's tool catalog.
    private static readonly HashSet<string> NativeGenerationOptions = new(StringComparer.Ordinal)
    {
        "stream_options", "temperature", "top_p", "reasoning_effort", "frequency_penalty", "presence_penalty", "seed",
        "max_tokens", "max_completion_tokens", "stop", "logit_bias", "logprobs", "top_logprobs", "response_format"
    };

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, ChatEndpointPath,
            Payload(request, false), ChatAuth(), headers, Json, ct);
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        await foreach (var frame in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, JsonElement>(client, ChatEndpointPath,
            Payload(request, true), Bearer(key), headers, Json, static _ => false, ct))
        {
            var error = Property(frame, "error");
            if (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new IOException(ProviderErrorText.Sanitize(String(error, "message"), [key]) is { Length: > 0 } message
                    ? $"OPInference stream failed: {message}" : "OPInference stream failed.");
            var update = frame.Deserialize<ChatCompletionUpdate>(Json) ?? throw new JsonException("OPInference returned an empty chat chunk.");
            if (update.Created == 0) update.Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            yield return update;
        }
    }

    private Dictionary<string, JsonElement> Payload(ChatCompletionOptions request, bool stream)
    {
        PrepareCompatibleRequest(request);
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true, scopedOverrides: NativeGenerationOptions);
        if (stream) body.TryAdd("stream_options", JsonSerializer.SerializeToElement(new { include_usage = true }));
        return body;
    }

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        var catalog = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(catalog, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var type = String(item, "modality")?.ToLowerInvariant() switch
            {
                "text" => "language",
                "embeddings" => "embedding",
                _ => null
            };
            if (type is null) continue;
            yield return new()
            {
                Id = id,
                Name = String(item, "name") ?? id,
                Type = type,
                OwnedBy = String(item, "owned_by") ?? Id,
                Description = String(item, "description"),
                Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = ReadInt(item, "context_length"),
                MaxTokens = ReadInt(item, "max_output_tokens"),
                Pricing = ReadRulePricing(Property(item, "pricing"))
            };
        }
    }

    private static int? ReadInt(JsonElement item, string field)
        => Property(item, field) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var value) ? value : null;

    private static ModelPricing? ReadRulePricing(JsonElement pricing)
    {
        var rates = ReadRulePrices(pricing);
        return rates.TryGetValue("input_tokens", out var input) || rates.TryGetValue("prompt_tokens", out input)
            ? new()
            {
                Input = input,
                Output = rates.GetValueOrDefault("output_tokens", rates.GetValueOrDefault("completion_tokens", 0m)),
                InputCacheRead = rates.GetValueOrDefault("cached_input_tokens", rates.GetValueOrDefault("input_cache_read_tokens"))
            }
            : null;
    }

    private static Dictionary<string, decimal> ReadRulePrices(JsonElement pricing)
    {
        var values = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in Array(Property(pricing, "rules")))
        {
            if (Property(rule, "match").ValueKind == JsonValueKind.Object) continue;
            if (String(rule, "unit") is not { Length: > 0 } unit) continue;
            if (ProviderPrices.TokenPrice(Property(rule, "usd")) is not { } usd || usd < 0) continue;
            var per = ProviderPrices.TokenPrice(Property(rule, "per")) ?? 1m;
            if (per <= 0) continue;
            values.TryAdd(unit, usd / per);
        }
        return values;
    }
}
