using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NoirdocRegistration
{
    public static IServiceCollection AddNoirdoc(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NoirdocProvider.Id, "https://api.noirdoc.de/v1/");
        return services.AddProvider<NoirdocProvider>(NoirdocProvider.Id, "anthropic-version", "anthropic-beta", "OpenAI-Beta",
            "X-Noirdoc-Shield", "X-Noirdoc-Mask", "X-Noirdoc-Tags");
    }
}

internal sealed class NoirdocProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleNativeGatewayText(clients, credentials, Id, preserveBatchTranscriptDetails: true), IDecisionsProvider,
      IImageProvider, IRerankingProvider, IStreamingTranscriptionProvider, IStreamingSpeechEventsProvider
{
    internal const string Id = "noirdoc";
    private readonly DecisionsEndpoint decisions = new(clients, credentials);
    protected override bool NativeTranscriptStreaming => true;
    protected override Func<JsonElement, string?> NativeErrorCode => body => String(Property(body, "error"), "code");

    protected override IEnumerable<string?> ReadModelTypes(JsonElement row) => String(row, "endpoint_family") switch
    {
        "chat" => ["language"], "embeddings" => ["embedding"], "rerank" => ["reranking"],
        "decision" => ["decision"], "stt" => ["transcription"], "tts" => ["speech"], "image_gen" => ["image"], _ => []
    };

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);
    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);

    private sealed class DecisionsEndpoint(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleSystemOne(clients, credentials, Id)
    {
        protected override bool SupportsImages => true;
        protected override bool AcceptsOption(JsonProperty option) => option.Name == "assets" && option.Value.ValueKind == JsonValueKind.Object;
        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images,
            JsonElement textState, Dictionary<string, object> questions)
        {
            var payload = ToObject(base.BuildPayload(request.Model, state, images, textState, questions));
            var assets = new System.Text.Json.Nodes.JsonObject();
            foreach (var field in DecisionRequests.Options(request, Id).Where(p => p.Name == "assets"))
                assets = ToObject(field.Value);
            var index = 0;
            foreach (var image in Array(images))
            {
                if (image.ValueKind != JsonValueKind.String || image.GetString()?.Split(";base64,", 2) is not [var mime, var data]
                    || mime is not ("data:image/png" or "data:image/jpeg" or "data:image/jpg" or "data:image/webp"))
                    throw new ProviderRequestException("Noirdoc requires inline PNG, JPEG or WebP assets.", 422);
                string name;
                do { name = $"img_{++index}"; } while (assets.ContainsKey(name));
                assets[name] = new System.Text.Json.Nodes.JsonObject { ["type"] = "image", ["format"] = mime[11..], ["data_base64"] = data };
            }
            if (assets.Count > 0) payload["assets"] = assets;
            return JsonSerializer.SerializeToElement(payload, WireJson);
        }
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => Transcriptions.StreamAsync(request, headers, ct);

    public override async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        if (result.Response?.Body is JsonElement raw) result.Usage = NativeUsage(raw);
        return result;
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamCompatibleSpeechAsync(request, headers, ct);
    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamCompatibleSpeechAsync(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Instructions = request.Instructions, Speed = request.Speed, Voice = request.Voice, ResponseFormat = request.OutputFormat?.Type,
            AdditionalProperties = request.ProviderOptions?.TryGetValue(Id, out var native) == true ? new() { [Id] = native } : null }, headers, ct);

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Stream == true) throw new ProviderRequestException("Noirdoc images do not stream.", 422);
        var key = ApiKey();
        using var client = CreateClient();
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "images/generations", body, Bearer(key), headers, Json, ct, errorCode: NativeErrorCode);
        return CompatibleImageGeneration.ReadInlineResult(NativeMediaOptions.SafeResult(raw, key), Id, request.OutputFormat ?? "png");
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Noirdoc supports image generation only.", 422);

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() is < 1 or > 1000
            || documents.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("Noirdoc requires 1–1000 text documents.");
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "query", "documents", "top_n", "stream" });
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "query", request.Query);
        body["documents"] = documents;
        if (request.TopN is { } count) NativeMediaOptions.Set(body, "top_n", count);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", body, Bearer(key), headers, Json, ct, errorCode: NativeErrorCode);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        if (Property(safe, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing rerank results.");
        return new()
        {
            Ranking = results.EnumerateArray().Select(row => new RerankingRanking
            {
                Index = ProviderModelJson.ReadInt32(row, "index") is >= 0 and var i && i < documents.GetArrayLength()
                    ? i : throw new JsonException("Invalid result index."),
                RelevanceScore = HttpFileTranscription.Number(row, "relevance_score") ?? throw new JsonException("Invalid relevance score.")
            }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Body = safe,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!) }
        };
    }
}
