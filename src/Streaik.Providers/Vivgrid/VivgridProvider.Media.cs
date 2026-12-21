using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class VivgridProvider : IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider,
    ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider, IRerankingProvider
{
    private readonly CompatibleTranscriptionEndpoints _transcriptions = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, acceptPlainText: true,
        legacyMetadata: true, bracketBatchArrays: false, acceptSubtitles: true);
    private static readonly HashSet<string> SpeechOptions = new(StringComparer.Ordinal) { "voice", "speed", "response_format" };
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var assets = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, assets, Id, ApiKey(), request, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Vivgrid supports image generation, not image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Vivgrid supports image generation, not image editing.", 422);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOptions);
        // This endpoint returns binary audio; the gateway supplies any requested event framing.
        foreach (var name in payload.Keys.Where(name => name.Equals("stream_format", StringComparison.OrdinalIgnoreCase)
            || name.Equals("stream", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(name);
        var format = SpeechWire.Format(payload.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } value ? value.GetString() : null);
        return SpeechWire.SendAsync(CreateClient(), Id, payload, ChatAuth(), headers, format, sse: false, ct);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => HttpFileTranscription.StreamAsync(this, request, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.NativeAsync(model, request, headers, ct, emulateStreaming: true);

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0)
            throw new ProviderRequestException("Reranking requires at least one document.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "query", request.Query);
        NativeMediaOptions.Set(payload, "documents", documents.EnumerateArray().Select(document =>
            document.ValueKind == JsonValueKind.String ? document.GetString()! : String(document, "text") ?? document.GetRawText()).ToArray());
        if (request.TopN is { } top) NativeMediaOptions.Set(payload, "top_n", top);
        var key = ApiKey();
        using var client = CreateClient();
        var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(key), headers, Json, ct);
        var raw = NativeMediaOptions.SafeResult(body, key);
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } results)
            throw new JsonException("Vivgrid returned no reranking results.");
        return new()
        {
            Ranking = results.EnumerateArray().Select(result => new RerankingRanking
            {
                Index = result.GetProperty("index").GetInt32(), RelevanceScore = result.GetProperty("relevance_score").GetDouble()
            }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { ModelId = String(raw, "model") ?? request.Model, Id = String(raw, "id"), Body = raw, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders).Where(entry => entry.Value is not null)
                    .ToDictionary(entry => entry.Key, entry => entry.Value!) }
        };
    }
}
