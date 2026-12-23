using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class VultrProvider : IImageProvider, IStreamingImagesProvider, IVideoProvider, IStreamingSpeechProvider
{
    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var assets = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, assets, Id, ApiKey(), request, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var count = (request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0);
        if (count < 1) throw new ProviderRequestException("Vultr image edits require an uploaded or inline image.");
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        foreach (var name in new[] { "image", "images", "mask", "stream", "partial_images" }) fields.Remove(name);
        var urls = fields.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } format && format.GetString() == "url" && request.Stream != true;
        Set(fields, "response_format", urls ? "url" : "b64_json");
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        var field = count == 1 ? "image" : "image[]";
        foreach (var file in request.ImageFiles ?? []) AddFile(form, field, file);
#pragma warning disable CS0618
        foreach (var image in request.Images ?? []) AddDataImage(form, field, image.FileId is null ? image.ImageUrl : null);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        else if (request.Mask is { } reference) AddDataImage(form, "mask", reference.FileId is null ? reference.ImageUrl : null);
#pragma warning restore CS0618
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "images/edits", form, "Bearer", key, headers, ct);
        var result = CompatibleImageGeneration.ReadResult(SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key), Id, request.OutputFormat ?? "png", wrapProviderMetadata: true);
        if (!urls)
        {
            using var assets = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(assets, result, ct);
        }
        return result;
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);
    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), edit: true, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt) || request.Duration is <= 0) throw new ProviderRequestException("Vultr video requires a prompt and a positive duration if supplied.");
        var fields = ReadScoped(Id, request.ProviderOptions, NativeVideoMedia.Controls);
        Set(fields, "model", request.Model);
        Set(fields, "prompt", request.Prompt);
        if (request.Duration is { } length) NativeVideoMedia.Default(fields, "seconds", length);
        if (request.Resolution is { } size) NativeVideoMedia.Default(fields, "size", size);
        var input = request.InputReferences?.ToArray() ?? [];
        if (input.Length > 1 || input.Length > 0 && request.Image is not null)
            throw new ProviderRequestException("Vultr accepts one video input reference.");
        if ((request.Image ?? input.FirstOrDefault()) is { } reference)
        {
            if (reference is not VideoFileUrl file || !Uri.TryCreate(file.Url, UriKind.Absolute, out var url)
                || url.Scheme != "https" || url.UserInfo.Length != 0)
                throw new ProviderRequestException("Vultr video input references require HTTPS URLs.", 422);
            NativeVideoMedia.Default(fields, "input_reference", request.Image is null ? (object)file.Url : new { image_url = file.Url });
        }
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "videos", fields, Bearer(key), headers, Json, ct);
        var operation = String(raw, "id");
        if (!NativeVideoMedia.ValidId(operation)) throw new JsonException("Invalid Vultr video operation ID.");
        var warnings = new List<object>();
        foreach (var (value, feature) in new (object?, string)[] { (request.Seed, "seed"), (request.Fps, "fps"), (request.N is > 1 ? request.N : null, "n"),
            (request.AspectRatio, "aspectRatio"), (request.FrameImages?.Any() == true ? true : null, "frameImages"), (request.GenerateAudio, "generateAudio") })
            if (value is not null) warnings.Add(new { type = "unsupported", feature });
        return new() { Operation = operation!, Warnings = warnings, ProviderMetadata = Metadata(Id, SafeResult(raw, key)),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = SafeHeaders(upstream) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid Vultr video operation.");
        var key = ApiKey();
        using var client = CreateClient();
        using var poll = await SendAsync(client, HttpMethod.Get, $"videos/{operation}", null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(poll, Json, ct);
        var status = String(raw, "status")?.ToLowerInvariant();
        VideoOperationStatusResult result;
        switch (status)
        {
            case "queued": case "in_progress": result = new VideoOperationPendingResult(); break;
            case "failed": case "canceled": case "cancelled":
                result = new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(raw, key,
                    ProviderErrorText.Sanitize(String(raw, "failure_reason"), [key]) ?? $"Vultr video {status}.") }; break;
            case "completed":
                using (var response = await SendAsync(client, HttpMethod.Get, $"videos/{operation}/content", null, "Bearer", key, headers, ct))
                {
                    var mime = response.Content.Headers.ContentType?.MediaType;
                    if (mime is not (null or "application/octet-stream") && !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Vultr returned an invalid video content type.");
                    await using var stream = await response.Content.ReadAsStreamAsync(ct);
                    var encoded = await BoundedBase64Async(stream, NativeVideoMedia.InlineLimit, ct);
                    if (encoded.Length == 0) throw new IOException("Vultr returned an empty video.");
                    result = NativeVideoMedia.Completed(encoded, mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true ? mime : "video/mp4");
                }
                break;
            default: throw new JsonException("Unknown Vultr video status.");
        }
        result.ProviderMetadata = Metadata(Id, SafeResult(raw, key));
        result.Response = new() { ModelId = String(raw, "model") ?? Id, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(poll) };
        return result;
    }

    private static Dictionary<string, string> SafeHeaders(Dictionary<string, string?> headers)
        => NativeHttp.SafeResponseMetadataHeaders(headers).Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!);
}
