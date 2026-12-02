using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.DeepInfra;

public static class DeepInfraRegistration
{
    public static IServiceCollection AddDeepInfra(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, "deepinfra", "https://api.deepinfra.com/");
        PublicMediaDelivery.AddClient(services, "deepinfra-assets");
        return services.AddProvider<DeepInfraProvider>("deepinfra", "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class DeepInfraProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IMessagesProvider, IRerankingProvider
{
    private const string Id = "deepinfra";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        messagesPath: "anthropic/v1/messages", responsesPath: "v1/responses");
    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "query", "queries", "documents", "top_n" };

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var catalog = await ModelCatalogAsync(key, "v1/models", ct);
        var decisions = await ModelCatalogAsync(key, "typesafe/v1/models", ct);
        var decisionModels = decisions.ValueKind == JsonValueKind.Array ? decisions : Property(decisions, "models");
        if (decisionModels.ValueKind != JsonValueKind.Array) throw new JsonException("Missing DeepInfra decision models.");
        var models = new Dictionary<string, Model>(StringComparer.Ordinal);
        foreach (var item in ModelItems(catalog))
        {
            if (String(item, "id") is not { Length: > 0 } model || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            models[model] = new() { Id = model, Name = String(item, "display_name") ?? model,
                Type = Modality(model, item), OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"),
                Created = ProviderModelJson.ReadCreated(item), ContextWindow = Property(item, "context_length") is { ValueKind: JsonValueKind.Number } context
                    && context.TryGetInt32(out var length) ? length : null };
        }
        foreach (var item in Array(decisionModels))
        {
            if (String(item, "name") is not { Length: > 0 } model) continue;
            models[model] = new() { Id = model, Name = model, OwnedBy = Id, Type = "decision", Description = String(item, "description"),
                Created = DateTimeOffset.TryParse(String(item, "release_date"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                    ? date.ToUnixTimeSeconds() : null };
        }
        foreach (var model in models.Values) yield return model;
    }

    private async Task<JsonElement> ModelCatalogAsync(string key, string path, CancellationToken ct)
    {
        var cacheKey = (Id, path, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        if (cache.TryGetValue(cacheKey, out JsonElement catalog)) return catalog;
        using var client = CreateClient();
        catalog = await NativeHttp.GetAsync<JsonElement>(client, path, Bearer(key), ct);
        var items = path == "v1/models" ? Property(catalog, "data") : catalog.ValueKind == JsonValueKind.Array ? catalog : Property(catalog, "models");
        if (items.ValueKind != JsonValueKind.Array) throw new JsonException("Missing DeepInfra model catalog.");
        cache.Set(cacheKey, catalog, TimeSpan.FromMinutes(15));
        return catalog;
    }

    private static IEnumerable<JsonElement> ModelItems(JsonElement catalog) => Array(Property(catalog, "data"));

    internal async Task<string> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        var key = ApiKey();
        try
        {
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lookup.CancelAfter(TimeSpan.FromSeconds(3));
            var catalog = await ModelCatalogAsync(key, "v1/models", lookup.Token);
            return Modality(model, ModelItems(catalog).FirstOrDefault(item => String(item, "id") == model));
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // A discovery outage must not disable the native text endpoints.
            return Modality(model);
        }
    }

    private static string Modality(string model, JsonElement item = default) => (String(item, "type") ?? String(item, "model_type"))?.ToLowerInvariant() switch
    {
        "text-to-image" or "image-to-image" or "image" => "image",
        "text-to-video" or "image-to-video" or "video" => "video",
        "text-to-speech" or "tts" or "speech" => "speech",
        "automatic-speech-recognition" or "speech-to-text" or "transcription" or "asr" => "transcription",
        "text-embeddings" or "embedding" or "embeddings" => "embedding",
        "reranker" or "rerank" or "reranking" => "reranking",
        "llm" or "language" or "text-generation" => "language",
        _ => model.ToLowerInvariant() switch
        {
            var id when id.Contains("rerank") => "reranking",
            var id when id.Contains("embed") => "embedding",
            var id when id.Contains("whisper") || id.Contains("transcri") || id.Contains("parakeet") => "transcription",
            var id when id.Contains("tts") || id.Contains("kokoro") || id.Contains("orpheus") || id.Contains("dia-") => "speech",
            var id when id.Contains("video") || id.Contains("wan2") || id.Contains("wan-2") || id.Contains("ltx-") => "video",
            var id when id.StartsWith("bria/") || id.Contains("flux") || id.Contains("stable-diffusion") || id.Contains("qwen-image")
                || id.Contains("imagen") || id.Contains("seedream") || id.Contains("z-image") => "image",
            _ => "language"
        }
    };

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var values = request.Documents?.Values ?? default;
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0 || request.TopN is <= 0 || string.IsNullOrWhiteSpace(request.Query))
            throw new ProviderRequestException("DeepInfra reranking requires a query, documents, and a positive topN when supplied.");
        var docs = Array(values).Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText()).ToArray();
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields);
        foreach (var name in new[] { "instruction", "service_tier" })
        {
            foreach (var field in payload.Keys.Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                var value = payload[field];
                if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw new ProviderRequestException($"{name} must be a string.");
                payload.Remove(field);
                if (value.ValueKind == JsonValueKind.String && value.GetString()!.Length > 0) payload[name] = value;
            }
        }
        NativeMediaOptions.Set(payload, "queries", Enumerable.Repeat(request.Query, docs.Length));
        NativeMediaOptions.Set(payload, "documents", docs);

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, InferencePath(request.Model), payload, Bearer(ApiKey()), headers, Json, ct);
        var scores = Property(body, "scores");
        if (scores.ValueKind != JsonValueKind.Array) throw new JsonException("Missing DeepInfra reranking scores.");
        var warnings = new List<object>();
        if (!string.Equals(request.Documents!.Type, "text", StringComparison.OrdinalIgnoreCase))
            warnings.Add(new { type = "unsupported", feature = "documents.type", details = "Documents are forwarded as strings." });
        if (scores.GetArrayLength() != docs.Length)
            warnings.Add(new { type = "provider_response_mismatch", feature = "scores", details = "Scores did not match the document count." });
        return new()
        {
            Ranking = Array(scores).Take(docs.Length).Select((score, i) => new RerankingRanking { Index = i, RelevanceScore = score.GetDouble() })
                .OrderByDescending(item => item.RelevanceScore).Take(request.TopN ?? int.MaxValue).ToArray(), Warnings = warnings,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { Body = body, Id = String(body, "id"), ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = SafeHeaders(upstream) }
        };
    }

    private static Dictionary<string, string> SafeHeaders(Dictionary<string, string?> upstream)
        => NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase);

    private static string InferencePath(string model)
    {
        var segments = model.Split('/');
        if (segments.Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".." || segment.Contains('\\')))
            throw new ProviderRequestException("Invalid DeepInfra model ID.");
        return "v1/inference/" + string.Join('/', segments.Select(Uri.EscapeDataString));
    }
}
