using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.SurplusIntelligence;

internal sealed partial class SurplusIntelligenceProvider : IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider,
    ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider, IVideoProvider
{
    private const string ImagePath = "v1/images/generations";
    private const string VideoPath = "v1/videos";
    private const int VideoLimit = 100 * 1024 * 1024;
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "stream" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream: false, mediaOptions: true, legacyMetadata: true);
        payload.Remove("partial_images");
        var (raw, _) = await NativeHttp.PostJsonAsync(client, ImagePath, payload, Bearer(key), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, request.OutputFormat ?? "png", wrapProviderMetadata: true);
        if (!string.Equals(request.ResponseFormat, "url", StringComparison.OrdinalIgnoreCase))
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        var key = ApiKey();
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream: true, mediaOptions: true, legacyMetadata: true);
        using var response = await MediaHttp.SendAsync(client, HttpMethod.Post, ImagePath, JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            await foreach (var raw in NativeHttp.ReadSseAsync<JsonElement>(response, Json, frame => String(frame, "type") is "image_generation.completed" or "error", ct))
            {
                if (String(raw, "url") is { Length: > 0 } url && String(raw, "b64_json") is null && request.ResponseFormat != "url")
                {
                    var (data, _) = await PublicMediaDelivery.DownloadAsync(delivery, url, "image/png", 20 * 1024 * 1024, ct);
                    var frame = raw.EnumerateObject().Where(x => x.Name != "url").ToDictionary(x => x.Name, x => x.Value);
                    NativeMediaOptions.Set(frame, "b64_json", data);
                    yield return NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(frame, Json), key, url);
                }
                else yield return NativeMediaOptions.SafeResult(raw, key);
            }
            yield break;
        }
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var result = CompatibleImageGeneration.ReadResult(body, Id, request.OutputFormat ?? "png", wrapProviderMetadata: true);
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        await foreach (var frame in CompatibleImageGeneration.CompleteBatchAsync(Task.FromResult(result), edit: false, ct)) yield return frame;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("SurplusIntelligence supports image generation, not image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("SurplusIntelligence supports image generation, not image editing.", 422);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakCoreAsync(request, headers, ct, stream: false);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakCoreAsync(request, headers, ct, stream: true);

    private async Task<HttpResponseMessage> SpeakCoreAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct, bool stream)
    {
        using var client = CreateClient();
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        if (string.IsNullOrWhiteSpace(request.Voice)) NativeMediaOptions.Set(payload, "voice", "alloy");
        if (!stream) payload.Remove("stream_format");
        return await MediaHttp.SendAsync(client, HttpMethod.Post, "v1/audio/speech", JsonContent.Create(payload, options: Json), "Bearer", ApiKey(), headers, ct);
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => transcription.StreamAsync(request, headers, ct);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("SurplusIntelligence video requires a prompt.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        if (request.Duration is { } seconds) NativeMediaOptions.Set(payload, "seconds", seconds.ToString(CultureInfo.InvariantCulture));
        if (request.Resolution is { Length: > 0 } size) NativeMediaOptions.Set(payload, "size", size);
        if ((request.Image ?? request.InputReferences?.FirstOrDefault()) is { } reference)
            NativeMediaOptions.Set(payload, "input_reference", new { image_url = NativeVideoMedia.Input(reference, "image", allowInline: true) });

        var warnings = new List<object>();
        if (request.AspectRatio is not null) Warn("aspectRatio");
        if (request.Seed is not null) Warn("seed");
        if (request.Fps is not null) Warn("fps");
        if (request.N is > 1) Warn("n");
        if (request.FrameImages?.Any() == true) Warn("frameImages");
        if (request.InputReferences?.Skip(1).Any() == true || request.Image is not null && request.InputReferences?.Any() == true) Warn("inputReferences");
        if (request.GenerateAudio is not null) Warn("generateAudio");

        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, VideoPath, payload, Bearer(key), headers, Json, ct);
        var operation = String(raw, "id");
        if (!NativeVideoMedia.ValidId(operation)) throw new JsonException("SurplusIntelligence returned no valid video operation ID.");
        return new() { Operation = operation!, Warnings = warnings, ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key)),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
                .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) } };

        void Warn(string feature) => warnings.Add(new { type = "unsupported", feature });
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid SurplusIntelligence video operation ID.");
        using var client = CreateClient();
        var key = ApiKey();
        var path = $"{VideoPath}/{Uri.EscapeDataString(operation)}";
        using var response = await MediaHttp.SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var metadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key));
        var info = new HeaderResponseData { ModelId = String(raw, "model") ?? Id, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var status = String(raw, "status")?.Trim().ToLowerInvariant();
        if (status is "failed" or "cancelled" or "canceled")
            return new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(raw, key, "SurplusIntelligence video generation failed."), Response = info, ProviderMetadata = metadata };
        if (status is not ("completed" or "succeeded")) return new VideoOperationPendingResult { Response = info, ProviderMetadata = metadata };

        using var media = await MediaHttp.SendAsync(client, HttpMethod.Get, path + "/content", null, "Bearer", key, headers, ct);
        var mime = media.Content.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream") mime = "video/mp4";
        if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new JsonException("SurplusIntelligence returned a non-video asset.");
        if (media.Content.Headers.ContentLength > VideoLimit) throw new IOException("SurplusIntelligence video output exceeds the size limit.");
        await using var stream = await media.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (await stream.ReadAsync(chunk, ct) is var read && read != 0)
        {
            if (buffer.Length + read > VideoLimit) throw new IOException("SurplusIntelligence video output exceeds the size limit.");
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == 0) throw new IOException("SurplusIntelligence returned an empty video asset.");
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length), MediaType = mime }],
            Response = info, ProviderMetadata = metadata };
    }
}
