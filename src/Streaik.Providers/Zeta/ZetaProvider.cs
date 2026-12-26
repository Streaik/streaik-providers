using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ZetaRegistration
{
    public static IServiceCollection AddZeta(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ZetaProvider.Id, "https://ai.zeta.nl/");
        return services.AddProvider<ZetaProvider>(ZetaProvider.Id);
    }
}

internal sealed class ZetaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IRerankingProvider, ITranscriptionProvider,
      INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "zeta";
    private const string Reranker = "qwen3-reranker-0.6b";
    private const string Transcription = "whisper-large-v3";
    private const int AudioLimit = 25_000_000;
    private const string CostHeader = "X-Zeta-Kosten";
    private static readonly JsonElement EuroDetails = JsonSerializer.SerializeToElement(new { currency = "EUR", vat_included = false, estimate = true });
    private readonly CompatibleTranscriptionEndpoints transcripts = new(clients, credentials, Id,
        includeResponseMetadata: true, batchResponseFormat: "json", acceptPlainText: true, acceptSubtitles: true,
        sanitizeResponseMetadata: true, legacyMetadata: true, preserveJsonMultipart: true, errorCode: ErrorCode);

    public bool UsesScopedChatOptions => true;
    protected override Func<JsonElement, string?> NativeErrorCode => ErrorCode;
    protected override Action<object, HttpResponseMessage> ObserveTextResponse => CaptureChat;
    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
    {
        if (request.Input.ValueKind == JsonValueKind.Array && request.Input.GetArrayLength() > 256)
            throw new ProviderRequestException("ZETA embeddings accept at most 256 inputs.", 422);
        return NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models.json", _ => { }, ct);
        var references = Rows(catalog).Where(Active).ToArray();
        var legacy = Rows(catalog).SelectMany(row => Strings(row, "legacy_ids")).ToHashSet(StringComparer.Ordinal);
        var known = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var row in references)
            foreach (var model in PublicIds(row)) known.TryAdd(model, row);

        var seen = new HashSet<(string, string)>();
        if (ConfiguredApiKey() is { } key && !string.IsNullOrWhiteSpace(key))
        {
            var authorized = await NativeHttp.GetAsync<JsonElement>(client, "v1/models", Bearer(key), ct);
            foreach (var row in Rows(authorized).Where(Active))
            {
                if (String(row, "id") is not { Length: > 0 } model || legacy.Contains(model)) continue;
                var reference = known.GetValueOrDefault(model);
                foreach (var type in Types(row).Concat(Types(reference)))
                    if (seen.Add((model, type))) yield return Describe(model, type, row, reference);
            }
        }
        else
        {
            foreach (var (model, row) in known)
                foreach (var type in Types(row))
                    if (!legacy.Contains(model) && seen.Add((model, type))) yield return Describe(model, type, row, default);
        }

        // These service endpoints select their own model; older authenticated catalogs can omit them.
        foreach (var row in references)
            foreach (var type in Types(row).Where(type => type is "transcription" or "reranking"))
            {
                var model = type == "transcription" ? Transcription : Reranker;
                if (!seen.Any(entry => entry.Item2 == type) && seen.Add((model, type))) yield return Describe(model, type, row, default);
            }
    }

    private static bool Active(JsonElement row) => String(row, "status") is null or "active";
    private static IEnumerable<JsonElement> Rows(JsonElement body) => Array(body.ValueKind == JsonValueKind.Array ? body : Property(body, "data"));
    private static IEnumerable<string> Strings(JsonElement row, string field)
        => Array(Property(row, field)).Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!);

    private static IEnumerable<string> PublicIds(JsonElement row)
    {
        if (String(row, "pinned_id") is { Length: > 0 } pinned) yield return pinned;
        if (String(row, "latest_id") is { Length: > 0 } latest) yield return latest;
        if (String(row, "id") is { Length: > 0 } id) yield return id;
        else if (String(row, "base_model") == "Qwen/Qwen3-Embedding-0.6B") yield return "qwen3-embedding-0.6b";
    }

    private static IEnumerable<string> Types(JsonElement row)
    {
        var endpoints = Strings(row, "endpoints").ToHashSet(StringComparer.Ordinal);
        var capabilities = Strings(row, "capabilities").ToHashSet(StringComparer.Ordinal);
        var role = String(row, "role");
        if (endpoints.Contains("/v1/chat/completions") || role is "tekst" or "beeld"
            || capabilities.Overlaps(["chat", "chat_completions", "tools", "reasoning", "json_schema", "vision"])) yield return "language";
        if (endpoints.Overlaps(["/v1/embeddings", "/embed"]) || role == "zoeken" || capabilities.Overlaps(["embedding", "embeddings"])) yield return "embedding";
        if (endpoints.Contains("/rerank") || role == "rangschikken" || capabilities.Overlaps(["rerank", "reranking"])) yield return "reranking";
        if (endpoints.Overlaps(["/v1/audio/transcriptions", "/transcribe"]) || role == "spraak" || capabilities.Contains("transcription")) yield return "transcription";
    }

    private Model Describe(string model, string type, JsonElement row, JsonElement reference) => new()
    {
        Id = model, Type = type, OwnedBy = Id,
        Name = String(row, "display_name") ?? String(row, "name") ?? String(reference, "name") ?? model,
        Description = String(row, "description") ?? String(reference, "description"),
        ContextWindow = ReadContextWindow(row) ?? ReadContextWindow(reference),
        MaxTokens = Integer(row, "max_output_tokens") ?? Integer(reference, "max_output_tokens"),
        Created = ProviderModelJson.ReadCreated(row)
    };

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == Transcription;

    internal async Task<bool> IsDiscoveredTranscriptionAsync(string model, CancellationToken ct)
    {
        await foreach (var entry in ListModelsAsync(ct))
            if (entry.Id == model && entry.Type == "transcription") return true;
        return false;
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (audio.CanSeek) ValidateAudio(audio.Length - audio.Position);
        return transcripts.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { } file)
            throw new ProviderRequestException("ZETA transcription requires one audio file.");
        ValidateAudio(file.Length);
        if (string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("ZETA transcription returns a complete result.", 422);
        return transcripts.NativeAsync(model, request, headers, ct);
    }

    private static void ValidateAudio(long length)
    {
        if (length <= 0) throw new ProviderRequestException("ZETA transcription requires nonempty audio.");
        if (length > AudioLimit) throw new ProviderRequestException("ZETA transcription accepts audio files up to 25 MB.", 413);
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() is < 1 or > 64
            || documents.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("ZETA reranking requires 1–64 text documents.");
        var body = new Dictionary<string, JsonElement> { ["documenten"] = documents };
        NativeMediaOptions.Set(body, "vraag", request.Query);
        if (request.TopN is { } top) NativeMediaOptions.Set(body, "top", top);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, "rerank", body, Bearer(key), headers, Json, ct, errorCode: ErrorCode);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        return new()
        {
            Ranking = MapRanking(raw, documents.GetArrayLength()), ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Body = safe,
                Headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!) }
        };
    }

    internal static RerankingRanking[] MapRanking(JsonElement raw, int count)
    {
        var scores = Property(raw, "scores").Deserialize<float[]>();
        var order = Property(raw, "volgorde").Deserialize<int[]>();
        if (scores is null || order is null || order.Any(i => i < 0 || i >= count) || order.Distinct().Count() != order.Length
            || scores.Any(score => !float.IsFinite(score))) throw new JsonException("Invalid ZETA reranking result.");

        // The reference doesn't specify whether scores use document or ranking order. Consider both
        // alignments, accepting only ones consistent with the returned descending relevance order.
        var ranked = scores.Length == order.Length && Descending(scores) ? scores : null;
        var indexed = scores.Length == count ? order.Select(i => scores[i]).ToArray() : null;
        if (indexed is not null && !Descending(indexed)) indexed = null;
        if (ranked is not null && indexed is not null && !ranked.SequenceEqual(indexed) || (ranked ?? indexed) is not { } aligned)
            throw new JsonException("ZETA returned reranking scores that cannot be matched reliably to documents.");
        return order.Select((index, rank) => new RerankingRanking { Index = index, RelevanceScore = aligned[rank] }).ToArray();

        static bool Descending(float[] values) => values.Zip(values.Skip(1), (left, right) => left >= right).All(value => value);
    }

    private static void CaptureChat(object value, HttpResponseMessage response)
    {
        var usage = value switch { ChatCompletion completion => completion.Usage, ChatCompletionUpdate chunk => chunk.Usage, _ => null };
        var fields = usage?.AdditionalProperties;
        var detail = fields?.GetValueOrDefault("cost_details") ?? default;
        var amount = ReportedProviderCost.Amount(fields?.GetValueOrDefault("cost") ?? default);
        if (amount is null && value is ChatCompletion && response.Headers.TryGetValues(CostHeader, out var values)
            && decimal.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var headerAmount) && headerAmount >= 0)
        {
            amount = headerAmount;
            detail = EuroDetails;
        }
        if (value is ChatCompletionUpdate && usage is null) return;
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var name in new[] { "X-Zeta-AI", "X-Zeta-Watermark", "X-Zeta-Watermark-Key", "X-Zeta-Wachttijd-Ms", "X-Zeta-Telt", "X-Ignored-Params" })
            if (response.Headers.TryGetValues(name, out var valuesForHeader)) headers[name] = string.Join(", ", valuesForHeader);
        if (amount is null && headers.Count == 0) return;

        var metadata = value switch
        {
            ChatCompletion completion => completion.MetadataExtensions,
            ChatCompletionUpdate chunk when chunk.AdditionalProperties?.GetValueOrDefault("metadata").ValueKind == JsonValueKind.Object
                => chunk.AdditionalProperties["metadata"].Deserialize<Dictionary<string, JsonElement>>(),
            _ => null
        } ?? new();
        var native = new Dictionary<string, object> { ["headers"] = headers };
        if (amount is { } cost)
        {
            native["cost"] = cost;
            native["cost_details"] = detail.ValueKind == JsonValueKind.Object ? detail : EuroDetails;
        }
        metadata[Id] = JsonSerializer.SerializeToElement(native, Json);
        if (value is ChatCompletion result) result.MetadataExtensions = metadata;
        else if (value is ChatCompletionUpdate update) (update.AdditionalProperties ??= [])["metadata"] = JsonSerializer.SerializeToElement(metadata, Json);
    }

    internal static JsonElement UsageForTelemetry(object? usage, Dictionary<string, JsonElement>? metadata)
        => UsageForTelemetry(usage, metadata?.GetValueOrDefault(Id) ?? default);

    internal static JsonElement UsageForTelemetry(object? usage, JsonElement reported)
    {
        var measured = usage is null ? new Dictionary<string, JsonElement>()
            : JsonSerializer.SerializeToElement(usage, Json).Deserialize<Dictionary<string, JsonElement>>() ?? new();
        if (String(Property(reported, "cost_details"), "currency") == "EUR" && ReportedProviderCost.Amount(Property(reported, "cost")) is { } amount)
        {
            measured["cost_eur"] = JsonSerializer.SerializeToElement(amount, Json);
            measured.TryAdd("cost_details", Property(reported, "cost_details"));
        }
        return JsonSerializer.SerializeToElement(measured, Json);
    }

    private static int? Integer(JsonElement row, string name)
        => Property(row, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var result) ? result : null;

    private static string? ErrorCode(JsonElement row) => String(Property(row, "error"), "code") ?? String(Property(row, "fout"), "code") ?? String(row, "fout");
}
