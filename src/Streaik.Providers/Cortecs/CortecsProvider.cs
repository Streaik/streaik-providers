using System.Runtime.CompilerServices;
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

public static class CortecsRegistration
{
    public static IServiceCollection AddCortecs(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, CortecsProvider.Id, "https://api.cortecs.ai/v1/");
        return services.AddProvider<CortecsProvider>(CortecsProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class CortecsProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider,
      ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, IStreamingTranscriptionProvider,
      INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "cortecs";
    private static readonly string[] OcrModels = ["mistral-ocr-4.0", "mistral-ocr-2512", "mistral-ocr-4.1"];
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id);
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null);

    public bool IsSpeechModel(string model) => ModelLeaf(model).Equals("chatterbox-turbo", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model)
    {
        var leaf = ModelLeaf(model);
        return leaf.StartsWith("whisper", StringComparison.OrdinalIgnoreCase) || leaf.StartsWith("voxtral-mini-transcribe", StringComparison.OrdinalIgnoreCase);
    }
    private static string ModelLeaf(string model) => model[(model.LastIndexOf('/') + 1)..];
    internal static bool IsOcrModel(string? model) => OcrModels.Contains(model, StringComparer.OrdinalIgnoreCase);

    private static readonly string[] ImageCatalogPaths = ["models?tag=Image-Gen", "models?tag=Image-Edit"];

    private async Task<JsonElement[]> ReadCatalogAsync(string key, IEnumerable<string> paths, CancellationToken ct)
    {
        using var client = CreateClient();
        var responses = await Task.WhenAll(paths.Select(path => NativeHttp.GetAsync<JsonElement>(client, path, Bearer(key), ct)));
        return responses.SelectMany(result => Array(result.ValueKind == JsonValueKind.Array ? result : Property(result, "data"))).ToArray();
    }

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        // Cortecs intersects multiple tag filters and defaults to Instruct. Query each capability separately.
        var models = await Task.WhenAll(ReadCatalogAsync(key, ["models", "models?tag=Embedding", "models?tag=Speech", "models?tag=Transcription",
            "models?tag=OCR", "models?tag=Rerank", "models?tag=Decision"], ct), ImageCatalogAsync(key, ct));
        return JsonSerializer.SerializeToElement(models.SelectMany(rows => rows));
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        if (model is "speed" or "balanced" or "cost" || IsOcrModel(model) || IsSpeechModel(model) || IsTranscriptionModel(model)) return false;
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) return false;
        try
        {
            return (await ImageCatalogAsync(key, ct)).Any(row => String(row, "id") == model && IsModelAvailable(row)
                && ReadModelTypes(row).Contains("image"));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<JsonElement[]> ImageCatalogAsync(string key, CancellationToken ct)
    {
        var cacheKey = (Id, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key))));
        if (cache.TryGetValue(cacheKey, out JsonElement[]? rows) && rows is not null) return rows;
        rows = await ReadCatalogAsync(key, ImageCatalogPaths, ct);
        cache.Set(cacheKey, rows, TimeSpan.FromMinutes(5));
        return rows;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) yield break;
        var curated = new Dictionary<string, Model>(StringComparer.OrdinalIgnoreCase);
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct)) curated.Add(model.Id, model);
        var seen = new HashSet<(string Id, string? Type)>();
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (curated.TryGetValue(model.Id, out var details))
            {
                if (model.Type == "model") model.Type = details.Type;
                model.Name = details.Name;
                model.Description ??= details.Description;
            }
            else if (IsSpeechModel(model.Id)) model.Type = "speech";
            else if (IsTranscriptionModel(model.Id)) model.Type = "transcription";
            if (seen.Add((model.Id.ToUpperInvariant(), model.Type))) yield return model;
        }
        foreach (var model in curated.Values)
            if (seen.Add((model.Id.ToUpperInvariant(), model.Type))) yield return model;
    }

    protected override IEnumerable<string?> ReadModelTypes(JsonElement model)
    {
        var types = Array(Property(model, "tags")).Where(tag => tag.ValueKind == JsonValueKind.String)
            .Select(tag => tag.GetString()?.ToLowerInvariant() switch
            {
                "instruct" or "ocr" => "language",
                "image-gen" or "image-edit" => "image",
                "embedding" => "embedding",
                "rerank" => "reranking",
                "decision" => "decision",
                "speech" => "speech",
                "transcription" => "transcription",
                _ => null
            }).OfType<string>().Distinct().ToArray();
        return types.Length > 0 ? types : base.ReadModelTypes(model);
    }

    protected override int? ReadContextWindow(JsonElement model)
        => Property(model, "context_size") is { ValueKind: JsonValueKind.Number } context && context.TryGetInt32(out var size)
            ? size : base.ReadContextWindow(model);

    protected override int? ReadMaxTokens(JsonElement model)
        => Property(model, "max_output_tokens") is { ValueKind: JsonValueKind.Number } max && max.TryGetInt32(out var tokens)
            ? tokens : base.ReadMaxTokens(model);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => ApplyPreference(base.ChatPayload(request, stream), request.Model);

    private static Dictionary<string, JsonElement> ApplyPreference(Dictionary<string, JsonElement> fields, string? model)
    {
        if (model is not ("speed" or "balanced" or "cost")) return fields;
        // The virtual model is the route, not an upstream model name. It wins over raw options.
        foreach (var key in fields.Keys.Where(key => key.Equals("preference", StringComparison.OrdinalIgnoreCase)).ToArray())
            fields.Remove(key);
        fields.Remove("model");
        fields["preference"] = JsonSerializer.SerializeToElement(model);
        return fields;
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (IsOcrModel(request.Model)) return OcrResponse(await ReadOcrAsync(request.Model!, request, ResponseJson.Default, "input", headers, ct));
        using var client = CreateClient();
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ResponseResult>(client, "responses",
            ResponsePayload(request, false), Bearer(ApiKey()), headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (IsOcrModel(request.Model))
        {
            var result = OcrResponse(await ReadOcrAsync(request.Model!, request, ResponseJson.Default, "input", headers, ct));
            foreach (var part in OcrResponseEvents(result)) yield return part;
            yield break;
        }
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ResponseStreamPart>(client, "responses",
            ResponsePayload(request, true), Bearer(ApiKey()), headers, ResponseJson.Default,
            part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct)) yield return part;
    }

    private static Dictionary<string, JsonElement> ResponsePayload(ResponseRequest request, bool stream)
        => ApplyPreference(NativeOptionsPayload.Build(request, Id, ResponseJson.Default, stream), request.Model);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsOcrModel(request.Model) ? CreateOcrMessageAsync(request, headers, ct) : _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsOcrModel(request.Model) ? StreamOcrMessageAsync(request, headers, ct) : _text.StreamMessageAsync(request, headers, ct);
}
