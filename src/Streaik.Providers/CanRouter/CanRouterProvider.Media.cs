using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.CanRouter;

internal sealed partial class CanRouterProvider : IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider,
    ITranscriptionProvider, INativeAudioTranscriptionProvider, IVideoProvider
{
    private const string VideoPath = "v1/videos/generations";
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "seconds", "duration" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var body = NativeOptionsPayload.Build(request, Id, Json);
        body.Remove("stream");
        body.Remove("partial_images");
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "v1/images/generations", body, Bearer(ApiKey()), headers, Json, ct);
        return CompatibleImageGeneration.ReadResult(raw, Id, request.OutputFormat ?? "png");
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var options = NativeOptionsPayload.Build(request, Id, Json);
        options.Remove("stream");
        options.Remove("partial_images");
        using var content = request.ImageFiles is { Length: > 0 } || request.MaskFile is not null
            ? EditForm(request, options) : (HttpContent)JsonContent.Create(options, options: Json);
        var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, "v1/images/edits", content, "Bearer", ApiKey(), headers, ct);
        return CompatibleImageGeneration.ReadResult(raw, Id, request.OutputFormat ?? "png");
    }

    private static MultipartFormDataContent EditForm(OpenAIImageEditRequest request, Dictionary<string, JsonElement> options)
    {
        var form = new MultipartFormDataContent();
        try
        {
            var fields = ToObject(options);
            fields.Remove("images");
            fields.Remove("mask");
            AddFields(form, fields);
            foreach (var file in request.ImageFiles ?? []) AddFile(form, "image[]", file);
            foreach (var image in request.Images ?? []) AddDataImage(form, "image[]", image.ImageUrl);
            if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
            else if (request.Mask is { } reference) AddDataImage(form, "mask", reference.ImageUrl);
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        yield return await CompatibleImageGeneration.CompleteAsStreamAsync(delivery, await GenerateImageAsync(request, headers, ct), false, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        yield return await CompatibleImageGeneration.CompleteAsStreamAsync(delivery, await EditImageAsync(request, headers, ct), true, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        request.Voice ??= "alloy";
        var body = NativeOptionsPayload.Build(request, Id, Json);
        body.Remove("stream_format"); // The gateway frames CanRouter's binary response for streaming callers.
        return await MediaHttp.SendAsync(client, HttpMethod.Post, "v1/audio/speech", JsonContent.Create(body, options: Json), "Bearer", ApiKey(), headers, ct);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ToObject(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls));
        payload["model"] = request.Model;
        payload["prompt"] = request.Prompt;
        if (request.Duration is { } duration) payload["seconds"] = duration.ToString(CultureInfo.InvariantCulture);
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, VideoPath, payload, Bearer(ApiKey()), headers, Json, ct);
        var id = String(body, "id");
        if (!ValidOperation(id)) throw new JsonException("CanRouter returned no valid video operation ID.");
        return new() { Operation = id!, ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidOperation(operation)) throw new ProviderRequestException("Invalid CanRouter video operation ID.");
        using var client = CreateClient();
        using var response = await MediaHttp.SendAsync(client, HttpMethod.Get, $"{VideoPath}/{Uri.EscapeDataString(operation)}", null, "Bearer", ApiKey(), headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var metadata = NativeMediaOptions.Metadata(Id, body);
        var info = new HeaderResponseData { ModelId = String(body, "model") ?? Id, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var status = String(body, "status")?.ToLowerInvariant();
        if (status is "failed" or "error" or "cancelled" or "canceled")
            return new VideoOperationErrorResult { Error = $"CanRouter video generation ended with status '{status}'.", Response = info, ProviderMetadata = metadata };
        if (status is not ("completed" or "succeeded"))
            return new VideoOperationPendingResult { Response = info, ProviderMetadata = metadata };
        if ((String(body, "video_url") ?? String(body, "url")) is not { Length: > 0 } url)
            return new VideoOperationErrorResult { Error = "CanRouter completed the video without a result URL.", Response = info, ProviderMetadata = metadata };
        using var delivery = CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "video/mp4", 20 * 1024 * 1024, ct);
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
            Response = info, ProviderMetadata = metadata };
    }

    private static bool ValidOperation(string? value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..") && !value.Any(char.IsControl);
}
