using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Nodion;

internal sealed partial class NodionProvider
{
    private const int TranscriptionFileLimit = 20 * 1024 * 1024;

    public override Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.GetFile("file")?.Length > TranscriptionFileLimit)
            throw new ProviderRequestException("Nodion transcription files are limited to 20 MiB.", 413);
        return base.TranscribeNativeAsync(model, request, headers, ct);
    }

    public override async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.StreamFormat is not (null or "" or "audio"))
            throw new ProviderRequestException("Nodion returns binary speech audio.", 422);
        using var upstream = await base.SpeakAsync(request, headers, ct);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        var metadata = NativeMediaOptions.Metadata(Id, new { headers = responseHeaders });
        var content = upstream.Content;
        upstream.Content = null;
        return new SpeechProviderResponse(content, metadata)
        {
            StatusCode = upstream.StatusCode,
            ResponseHeaders = responseHeaders
        };
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0
            || Array(documents).Any(d => d.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("Nodion reranking requires a nonempty array of strings.");

        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "query", "documents", "top_n" });
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "query", request.Query);
        body["documents"] = documents;
        if (request.TopN is { } top) NativeMediaOptions.Set(body, "top_n", top);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", body, Bearer(key), headers, Json, ct, errorCode: ErrorCode);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var safeHeaders = NativeHttp.SafeResponseMetadataHeaderValues(upstream);
        if (Property(safe, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing Nodion reranking results.");
        return new()
        {
            Ranking = Array(results).Select(row => new RerankingRanking { Index = Property(row, "index").GetInt32(),
                RelevanceScore = Property(row, "relevance_score").GetDouble() }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { ModelId = String(safe, "model") ?? request.Model, Id = String(safe, "id") ?? safeHeaders.GetValueOrDefault("X-Request-ID"),
                Body = safe, Timestamp = DateTime.UtcNow, Headers = safeHeaders }
        };
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        var format = body.GetValueOrDefault("response_format");
        if (format.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            && (format.ValueKind != JsonValueKind.String || format.GetString() != "b64_json"))
            throw new ProviderRequestException("Nodion images are available as b64_json only.", 422);
        body.Remove("partial_images");
        body.Remove("stream");
        NativeMediaOptions.Set(body, "response_format", "b64_json");
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "images/generations", body, Bearer(key), headers, Json, ct, errorCode: ErrorCode);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        if (Array(Property(safe, "data")).Any(image => string.IsNullOrWhiteSpace(String(image, "b64_json"))))
            throw new JsonException("Nodion returned an image without inline data.");
        var result = CompatibleImageGeneration.ReadInlineResult(safe, Id, "png");
        var metadata = result.AdditionalProperties!["providerMetadata"];
        return ImageProviderUsage.Capture(result, Property(metadata, Id), NativeHttp.SafeResponseMetadataHeaderValues(upstream), Property(safe, "usage"));
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Nodion supports image generation, not image editing.", 422);
}
