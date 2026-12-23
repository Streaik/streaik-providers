using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class VultrRegistration
{
    public static IServiceCollection AddVultr(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VultrProvider.Id, "https://api.vultrinference.com/v1/");
        PublicMediaDelivery.AddClient(services, VultrProvider.Assets);
        return services.AddProvider<VultrProvider>(VultrProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class VultrProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleNativeGatewayText(clients, credentials, Id), IRerankingProvider, IDecisionsProvider, IStreamingTranscriptionProvider
{
    internal const string Id = "vultr", Assets = "vultr-assets";
    private static readonly (string Group, string Type)[] Groups =
        [("chat", "language"), ("audio", "speech"), ("speech", "speech"), ("image", "image"), ("images", "image"),
         ("video", "video"), ("videos", "video"), ("embedding", "embedding"), ("embeddings", "embedding"), ("rerank", "rerank"),
         ("reranking", "rerank"), ("decision", "decision"), ("decisions", "decision"), ("transcription", "transcription"), ("transcriptions", "transcription")];

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        using var client = CreateClient();
        var result = await NativeHttp.GetAsync<JsonElement>(client, "models/all", Bearer(key), ct);
        var models = new List<Model>();
        var seen = new HashSet<(string, string)>();
        foreach (var (group, type) in Groups)
            foreach (var item in Array(Property(result, group)))
            {
                if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False || !seen.Add((id, type))) continue;
                var model = new Model { Id = id, Type = type, Name = String(item, "name") ?? id, OwnedBy = String(item, "owned_by") ?? Id,
                    Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item), ContextWindow = ReadContextWindow(item), MaxTokens = ReadMaxTokens(item) };
                models.Add(model);
                yield return model;
            }

        if (models.Any(model => model.Type == "speech"))
        {
            var raw = await OptionalCatalogAsync(client, "audio/voices", key, ct);
            var voices = raw.ValueKind == JsonValueKind.Object ? raw.EnumerateObject().SelectMany(group => Array(group.Value)) : [];
            foreach (var item in voices)
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } voice)
                    foreach (var speech in models.Where(model => model.Type == "speech"))
                        if (seen.Add(($"{speech.Id}/{voice}", "speech")))
                            yield return new() { Id = $"{speech.Id}/{voice}", Name = $"{speech.Name}/{voice}", OwnedBy = speech.OwnedBy, Type = "speech", Tags = ["voice"] };
        }

        if (models.Any(model => model.Type == "language"))
        {
            var raw = await OptionalCatalogAsync(client, "vector_store", key, ct);
            foreach (var collection in Array(Property(raw, "collections")))
                if (String(collection, "id") is { Length: > 0 } store)
                    foreach (var language in models.Where(model => model.Type == "language"))
                        if (seen.Add(($"{language.Id}/{store}", "language")))
                            yield return new() { Id = $"{language.Id}/{store}", Name = $"{language.Name}/{store}", OwnedBy = language.OwnedBy,
                                Type = "language", Description = $"Vector store: {String(collection, "name") ?? store}" };
        }
    }

    private static async Task<JsonElement> OptionalCatalogAsync(HttpClient client, string path, string key, CancellationToken ct)
    {
        try { return await NativeHttp.GetAsync<JsonElement>(client, path, Bearer(key), ct); }
        catch (HttpRequestException) when (!ct.IsCancellationRequested) { return default; }
    }

    protected override bool NativeTranscriptStreaming => true;

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => Transcriptions.StreamAsync(request, headers, ct);

    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        if (request.Input.Length > 2000) throw new ProviderRequestException("Vultr speech input is limited to 2,000 characters.");
        var slash = request.Model.LastIndexOf('/');
        // Vultr's speech model IDs and voice names are separate native fields.
        if (slash > 0 && slash < request.Model.Length - 1)
        {
            Set(body, "model", request.Model[..slash]);
            Set(body, "voice", request.Model[(slash + 1)..]);
        }
        if (body.GetValueOrDefault("voice") is not { ValueKind: JsonValueKind.String } voice || string.IsNullOrWhiteSpace(voice.GetString()))
            throw new ProviderRequestException("Vultr speech requires a voice.");
        foreach (var field in new[] { "instructions", "response_format", "speed", "language", "streaming" }) body.Remove(field);
    }

    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n", "stream" };

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Documents is not { Type: "text", Values.ValueKind: JsonValueKind.Array } input || input.Values.GetArrayLength() == 0
            || Array(input.Values).Any(item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            || request.TopN is <= 0 || string.IsNullOrWhiteSpace(request.Query))
            throw new ProviderRequestException("Vultr reranking requires a query, nonempty text documents, and a positive topN if supplied.");
        var payload = ReadScoped(Id, request.ProviderOptions, RerankFields);
        Set(payload, "model", request.Model);
        Set(payload, "query", request.Query);
        payload["documents"] = input.Values;
        if (request.TopN is { } top) Set(payload, "top_n", top);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(key), headers, Json, ct);
        raw = SafeResult(raw, key);
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } items) throw new JsonException("Missing Vultr reranking results.");
        var ranking = Array(items).Select(item =>
        {
            var score = Property(item, "score");
            if (score.ValueKind == JsonValueKind.Undefined) score = Property(item, "relevance_score");
            if (Property(item, "index") is not { ValueKind: JsonValueKind.Number } index || !index.TryGetInt32(out var i)
                || i < 0 || i >= input.Values.GetArrayLength() || score.ValueKind != JsonValueKind.Number || !score.TryGetDouble(out var value) || !double.IsFinite(value))
                throw new JsonException("Invalid Vultr reranking result.");
            return new RerankingRanking { Index = i, RelevanceScore = value };
        }).ToArray();
        return new() { Ranking = ranking, ProviderMetadata = Metadata(Id, raw), Response = new() { Id = String(raw, "id"), ModelId = request.Model,
            Body = raw, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!) } };
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.AdditionalProperties = Read(Id, request.AdditionalProperties, DecisionFields, legacyMetadata: true);
        var key = ApiKey();
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideAsync(client, "systemone", key, request, headers, ct, normalize: body =>
        {
            var safe = SafeResult(body, key);
            var mapped = ToObject(safe);
            mapped["providerMetadata"] = JsonSerializer.SerializeToNode(Metadata(Id, safe), Json);
            return JsonSerializer.SerializeToElement(mapped, Json);
        });
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ProviderOptions?.ContainsKey(Id) == true) request.ProviderOptions = Metadata(Id, ReadScoped(Id, request.ProviderOptions, DecisionFields));
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideAsync(client, "systemone", ApiKey(), Id, request, headers, ct, sanitizeMetadata: true);
    }

    private static readonly HashSet<string> DecisionFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "state", "questions", "stream", "safety_identifier", "prompt_cache_key", "prompt_cache_options" };
}
