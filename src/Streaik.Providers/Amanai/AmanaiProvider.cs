using System.Net;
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

namespace Streaik.Providers;

public static class AmanaiRegistration
{
    public static IServiceCollection AddAmanai(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AmanaiProvider.Id, "https://api.amanai.sh/v1/");
        PublicMediaDelivery.AddClient(services, AmanaiProvider.Assets);
        return services.AddProvider<AmanaiProvider>(AmanaiProvider.Id, "anthropic-version", "anthropic-beta", "Idempotency-Key", "X-Request-ID");
    }
}

internal sealed partial class AmanaiProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider, IRerankingProvider
{
    internal const string Id = "amanai";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id,
        defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true,
        scopedMessageOverrides: new HashSet<string>(StringComparer.Ordinal) { "thinking" });

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "chat/completions", ChatPayload(request, false), ChatAuth(), headers, Json, ct);
        if (Property(raw, "error").ValueKind == JsonValueKind.Object || Property(raw, "choices").ValueKind != JsonValueKind.Array)
            throw new JsonException("Amanai did not return a chat completion.");
        return raw.Deserialize<ChatCompletion>(Json)!;
    }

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
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var auth = ChatAuth();
        var seen = new HashSet<(string, string)>();
        foreach (var (path, type) in new (string, string?)[] { ("models", null), ("models?type=embedding", "embedding"), ("models?type=rerank", "rerank") })
        {
            JsonElement raw;
            try { raw = await NativeHttp.GetAsync<JsonElement>(client, path, auth, ct); }
            catch (HttpRequestException ex) when (type is not null
                && (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound || (int?)ex.StatusCode >= 500))
            {
                // Typed discovery is independent; do not hide the chat catalog if the media backend is unavailable.
                continue;
            }
            foreach (var row in Array(Property(raw, "data")))
            {
                if (String(row, "id") is not { Length: > 0 } id || Property(row, "active").ValueKind == JsonValueKind.False) continue;
                var kind = type ?? ModelType(id, String(row, "modality") ?? String(row, "type"));
                if (kind is null || !seen.Add((id, kind))) continue;
                // The gateway adds its routing prefix. The provider's own amanai/ prefix remains part of its native ID.
                yield return new() { Id = id, Type = kind, Name = String(row, "display_name") ?? String(row, "name") ?? id,
                    OwnedBy = String(row, "owned_by") ?? Id, Description = String(row, "description"),
                    ContextWindow = ReadContextWindow(row), MaxTokens = Integer(row, "max_output") ?? ReadMaxTokens(row) };
            }
        }
    }

    private static string? ModelType(string id, string? modality) => id switch
    {
        "amanai/gpt-live" or "amanai/grok-voice-3.0" or "amanai/jev-1.13" or "amanai/sam-3.1" => null,
        Speech => "speech",
        _ when IsFileTranscription(id) => "transcription",
        _ when IsImage(id) => "image",
        "amanai/grok-imagine-video" or "amanai/grok-imagine-video-1.5" or "amanai/grok-imagine-video-1.5-lite" => null,
        _ => modality switch
        {
            null or "chat" or "language" or "text" or "text_generation" => "language",
            "embedding" or "rerank" => modality,
            _ => null
        }
    };

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var docs = request.Documents?.Values ?? default;
        if (docs.ValueKind != JsonValueKind.Array || docs.GetArrayLength() == 0 || docs.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("Amanai reranking requires an array of text documents.", 422);
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" });
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "query", request.Query);
        body["documents"] = docs;
        if (request.TopN is { } top) NativeMediaOptions.Set(body, "top_n", top);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", body, Bearer(key), headers, Json, ct);
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing Amanai rerank results.");
        var indices = new HashSet<int>();
        var ranking = results.EnumerateArray().Select(row =>
        {
            if (Integer(row, "index") is not { } index || index < 0 || index >= docs.GetArrayLength() || !indices.Add(index)
                || Property(row, "relevance_score") is not { ValueKind: JsonValueKind.Number } score || !score.TryGetSingle(out var value) || !float.IsFinite(value))
                throw new JsonException("Invalid Amanai rerank result.");
            return new RerankingRanking { Index = index, RelevanceScore = value };
        }).ToArray();
        var safe = NativeMediaOptions.SafeResult(raw, key);
        return new() { Ranking = ranking, ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = String(raw, "model") ?? request.Model, Body = safe,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(x => x.Key, x => x.Value ?? "") } };
    }

    private static int? Integer(JsonElement source, string name)
        => Property(source, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var value) ? value : null;
}
