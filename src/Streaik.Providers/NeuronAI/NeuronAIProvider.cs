using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.NeuronAI;

public static class NeuronAIRegistration
{
    public static IServiceCollection AddNeuronAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NeuronAIProvider.Id, "https://my.neuronai.uz/api/v1/");
        return services.AddProvider<NeuronAIProvider>(NeuronAIProvider.Id, "Idempotency-Key");
    }
}

internal sealed partial class NeuronAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IRerankingProvider, INativeAudioSpeechProvider,
      ITranscriptionProvider, IRawAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "neuronai";
    private const string Speech = "tts", Transcription = "stt";
    private static readonly HashSet<string> ChatOverrides = new(StringComparer.OrdinalIgnoreCase)
        { "max_tokens", "temperature", "top_p", "stop", "parallel_tool_calls" };
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents" };
    private static readonly string[] MetadataHeaders = ["X-Cost", "X-Balance", "X-Character-Count", "X-Voice-Custom", "X-Latency-Ms", "Idempotency-Replayed"];

    public bool IsSpeechModel(string model) => model == Speech || model.StartsWith(Speech + "/", StringComparison.Ordinal) && model.Length > Speech.Length + 1;
    public bool IsTranscriptionModel(string model) => model == Transcription;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        yield return Describe(Speech, "NeuronAI TTS", "speech");
        yield return Describe(Transcription, "NeuronAI STT", "transcription");
        // The upstream models endpoint lists chat models only.
        yield return Describe("bge-m3", "BGE-M3", "embedding");
        yield return Describe("bge-reranker-v2-m3", "BGE Reranker v2 M3", "reranking");

        using var client = CreateClient();
        var auth = NativeHttp.Bearer(key);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var voices = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var path = cursor is null ? "tts/voices" : $"tts/voices?cursor={Uri.EscapeDataString(cursor)}";
            var body = await NativeHttp.GetAsync<JsonElement>(client, path, auth, ct);
            var data = Property(body, "data");
            if (data.ValueKind != JsonValueKind.Array) throw new JsonException("NeuronAI returned no voice list.");
            foreach (var voice in data.EnumerateArray())
                if (String(voice, "id") is { Length: > 0 } id && voices.Add(id))
                    yield return Describe($"{Speech}/{id}", String(voice, "name") ?? id, "speech", ["voice"]);
            cursor = String(body, "next_cursor");
            if (!string.IsNullOrEmpty(cursor) && (!cursors.Add(cursor) || cursors.Count >= 100))
                throw new JsonException("NeuronAI voice discovery did not terminate.");
        } while (!string.IsNullOrEmpty(cursor));

        await foreach (var model in base.ListModelsAsync(ct))
        {
            model.Type = "language";
            yield return model;
        }
    }

    private static Model Describe(string id, string name, string type, string[]? tags = null)
        => new() { Id = id, Name = name, Type = type, Tags = tags, OwnedBy = Id };

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true, scopedOverrides: ChatOverrides);

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "chat/completions", ChatPayload(request, false), ChatAuth(), headers, Json, ct);
        var result = body.Deserialize<ChatCompletion>(Json) ?? throw new JsonException("Missing NeuronAI chat completion.");
        (result.MetadataExtensions ??= new())[Id] = JsonSerializer.SerializeToElement(new { headers = SafeHeaders(upstream) }, Json);
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        using var message = NativeHttp.Post("chat/completions", ChatPayload(request, true), NativeHttp.Bearer(key), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var first = true;
        await foreach (var part in NativeHttp.ReadSseAsync<ChatCompletionUpdate>(response, Json,
            part => part.AdditionalProperties?.ContainsKey("error") == true, ct))
        {
            if (part.AdditionalProperties?.TryGetValue("error", out var error) == true)
                part.AdditionalProperties["error"] = NativeMediaOptions.SafeResult(error, key);
            if (first)
            {
                var extras = part.AdditionalProperties ??= new();
                var raw = extras.GetValueOrDefault("metadata");
                var metadata = raw.ValueKind == JsonValueKind.Object
                    ? raw.EnumerateObject().ToDictionary(field => field.Name, field => field.Value) : new();
                metadata.TryAdd(Id, JsonSerializer.SerializeToElement(new { headers = MediaHeaders(response, key) }, Json));
                extras["metadata"] = JsonSerializer.SerializeToElement(metadata, Json);
                first = false;
            }
            yield return part;
        }
    }

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, string?> EmbeddingResponseHeaders(Dictionary<string, string?> headers) => SafeHeaders(headers);

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankControls);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "query", request.Query);
        body["documents"] = request.Documents?.Values ?? default;
        if (request.TopN is { } top) NativeMediaOptions.Set(body, "top_n", top);
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", body, ChatAuth(), headers, Json, ct);
        var results = Property(raw, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("Missing NeuronAI reranking results.");
        return new()
        {
            Ranking = results.EnumerateArray().Select(item => new RerankingRanking
            {
                Index = item.GetProperty("index").GetInt32(), RelevanceScore = item.GetProperty("relevance_score").GetDouble()
            }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { ModelId = request.Model, Id = String(raw, "id"), Body = raw, Timestamp = DateTime.UtcNow,
                Headers = SafeHeaders(upstream).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) }
        };
    }

    private Dictionary<string, string?> SafeHeaders(Dictionary<string, string?> upstream)
    {
        var safe = NativeHttp.SafeResponseMetadataHeaders(upstream);
        foreach (var name in MetadataHeaders)
            if (upstream.TryGetValue(name, out var value)) safe[name] = value;
        var key = ApiKey();
        return safe.Where(pair => pair.Value is not null && !pair.Value.Contains(key, StringComparison.Ordinal)).ToDictionary(StringComparer.OrdinalIgnoreCase);
    }

    internal Dictionary<string, string> NativeMediaHeaders(HttpResponseMessage upstream) => MediaHeaders(upstream, ApiKey());

    private static Dictionary<string, string> MediaHeaders(HttpResponseMessage upstream, string key)
    {
        var safe = NativeHttp.SafeResponseMetadataHeaders(upstream);
        foreach (var name in MetadataHeaders)
            if (upstream.Headers.TryGetValues(name, out var values)) safe[name] = string.Join(", ", values);
        if (upstream.Content.Headers.ContentDisposition is { } disposition) safe["Content-Disposition"] = disposition.ToString();
        return safe.Where(pair => !pair.Value.Contains(key, StringComparison.Ordinal)).ToDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
