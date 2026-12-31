using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.CanRouter;

internal sealed partial class CanRouterProvider : IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider,
    IStreamingTranscriptionProvider, IVideoProvider
{
    private const string VideoPath = "videos/generations";
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "seconds", "duration" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, ApiKey(), request, headers, ct,
            requestDefaultFormat: false);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var options = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        options.Remove("stream");
        options.Remove("partial_images");
        if (request.ImageFiles is not { Length: > 0 } && request.Images?.Any() != true)
            throw new ProviderRequestException("Image editing requires at least one image.");
        using var content = EditForm(request, options);
        var key = ApiKey();
        var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/edits", content, "Bearer", key, headers, ct);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, request.OutputFormat ?? "png", wrapProviderMetadata: true);
        if (NativeMediaOptions.StringOption(options, "response_format") != "url" || request.Stream == true)
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    private static MultipartFormDataContent EditForm(OpenAIImageEditRequest request, Dictionary<string, JsonElement> options)
    {
        var form = new MultipartFormDataContent();
        try
        {
            var fields = ToObject(options);
            fields.Remove("image");
            fields.Remove("image[]");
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

    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        if (!body.ContainsKey("voice")) NativeMediaOptions.Set(body, "voice", "alloy");
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    protected override bool NativeTranscriptStreaming => true;

    public override Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.TranscribeAsync(model, audio, mediaType, fileName, model.EndsWith("/translate", StringComparison.OrdinalIgnoreCase) ? null : language,
            options, headers, ct);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => Transcriptions.StreamAsync(request, headers, ct);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ToObject(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls));
        payload["model"] = request.Model;
        payload["prompt"] = request.Prompt;
        if (request.Duration is { } duration) payload["seconds"] = duration.ToString(CultureInfo.InvariantCulture);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, VideoPath, payload, Bearer(key), headers, Json, ct);
        var body = NativeMediaOptions.SafeResult(raw, key);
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
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), ApiKey());
        var metadata = NativeMediaOptions.Metadata(Id, body);
        var info = new HeaderResponseData { ModelId = String(body, "model") ?? Id, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var status = String(body, "status")?.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(status)) throw new JsonException("Missing CanRouter video status.");
        if (status is "failed" or "error" or "cancelled" or "canceled")
            return new VideoOperationErrorResult { Error = $"CanRouter video generation ended with status '{status}'.", Response = info, ProviderMetadata = metadata };
        if (status is not ("completed" or "succeeded"))
            return new VideoOperationPendingResult { Response = info, ProviderMetadata = metadata };
        if ((String(body, "video_url") ?? String(body, "url")) is not { Length: > 0 } url)
            return new VideoOperationErrorResult { Error = "CanRouter completed the video without a result URL.", Response = info, ProviderMetadata = metadata };
        using var delivery = CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "video/mp4", 20 * 1024 * 1024, ct);
        if (data.Length == 0) throw new IOException("CanRouter returned an empty video.");
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
            Response = info, ProviderMetadata = metadata };
    }

    private static bool ValidOperation(string? value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..") && !value.Any(char.IsControl);
}
