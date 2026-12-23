using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class VeniceProvider : IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "stream", "partial_images", "response_format", "output_compression", "background", "moderation", "user", "mask", "input_fidelity", "modelId" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImageOptions(request, request.Size);
        Set(fields, "model", request.Model);
        Set(fields, "prompt", request.Prompt);
        if (request.N is { } count) NativeVideoMedia.Default(fields, "variants", Math.Clamp(count, 1, 4));
        if (request.OutputFormat is { } format) NativeVideoMedia.Default(fields, "format", ImageFormat(format));
        if (fields.Remove("style", out var style)) fields.TryAdd("style_preset", style);
        fields.Remove("content_type");
        return SendImagesAsync("image/generate", JsonContent.Create(fields, options: Json), request.OutputFormat, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Mask is not null || request.MaskFile is not null) throw new ProviderRequestException("Venice does not support image masks.", 422);
        var fields = ImageOptions(request, request.Size);
        if (request.OutputFormat is { } format) NativeVideoMedia.Default(fields, "output_format", ImageFormat(format));
        var encoding = fields.Remove("content_type", out var configured) && configured.ValueKind == JsonValueKind.String ? configured.GetString() : null;
        if (encoding is not (null or "application/json" or "multipart/form-data")) throw new ProviderRequestException("Invalid Venice image content_type.");
        var uploads = request.ImageFiles ?? [];
        var references = (request.Images ?? []).Select(image => ImageReference(image)).ToList();
        var count = uploads.Length + references.Count;
        var utility = request.Model is "upscale" or "upscaler" or "background-remove";
        if (!utility)
        {
            Set(fields, "modelId", request.Model);
            Set(fields, "prompt", request.Prompt);
        }
        var nativeImage = fields.ContainsKey("image") || fields.ContainsKey("image_url") || fields.ContainsKey("images");
        if (count == 0 && !nativeImage || count > (utility ? 1 : 3))
            throw new ProviderRequestException(utility ? "This Venice operation expects one image." : "Venice image editing expects one to three images.");
        var multiple = count > 1 || count == 0 && Property(JsonSerializer.SerializeToElement(fields, Json), "images").ValueKind == JsonValueKind.Array;
        var path = utility ? "image/" + (request.Model == "upscaler" ? "upscale" : request.Model) : multiple ? "image/multi-edit" : "image/edit";
        var field = multiple ? "images" : "image";
        var hasUrl = references.Any(reference => !reference.StartsWith("data:", StringComparison.OrdinalIgnoreCase));
        if (count > 0) foreach (var name in new[] { "image", "images", "image_url" }) fields.Remove(name);
        if (encoding == "multipart/form-data" && hasUrl) throw new ProviderRequestException("Hosted image URLs require JSON for Venice image editing.");
        if (count != 0 && (encoding == "multipart/form-data" || encoding is null && !hasUrl))
        {
            using var form = new MultipartFormDataContent();
            foreach (var (name, value) in fields)
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
            foreach (var upload in uploads) AddFile(form, field, upload);
            foreach (var reference in references) AddDataImage(form, field, reference);
            return await SendImagesAsync(path, form, request.OutputFormat, headers, ct);
        }

        foreach (var upload in uploads) references.Add(await CompatibleImageGeneration.DataImageAsync(upload, ct));
        if (references.Count != 0) Set(fields, field, multiple ? (object)references : references[0]);
        return await SendImagesAsync(path, JsonContent.Create(fields, options: Json), request.OutputFormat, headers, ct);
    }

    private static string ImageReference(OpenAIImageReference image)
    {
#pragma warning disable CS0618
        if (image.FileId is not null || image.ImageUrl is not { Length: > 0 } url) throw new ProviderRequestException("Venice requires inline images or hosted URLs, not file IDs.");
#pragma warning restore CS0618
        if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0) return url;
        throw new ProviderRequestException("Invalid Venice image input.");
    }

    private static string ImageFormat(string format) => format.ToLowerInvariant() is "jpg" or "jpeg" ? "jpeg" : format.ToLowerInvariant();

    private static Dictionary<string, JsonElement> ImageOptions<T>(T request, string? size)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        foreach (var name in body.Keys.Where(key => ImageFields.Contains(key) || key is "model" or "size" or "n" or "output_format").ToArray()) body.Remove(name);
        if (size?.ToUpperInvariant() is ("1K" or "2K" or "4K") and var resolution) NativeVideoMedia.Default(body, "resolution", resolution);
        else if (size?.Split(['x', 'X'], StringSplitOptions.TrimEntries) is [var w, var h]
            && int.TryParse(w, out var width) && width > 0 && int.TryParse(h, out var height) && height > 0)
        {
            NativeVideoMedia.Default(body, "width", width);
            NativeVideoMedia.Default(body, "height", height);
        }
        return body;
    }

    private async Task<OpenAIImagesResponse> SendImagesAsync(string path, HttpContent content, string? outputFormat,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        using (var client = CreateClient())
        {
            var key = ApiKey();
            using var response = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
            var mime = response.Content.Headers.ContentType?.MediaType;
            var format = ImageFormat(outputFormat ?? "png");
            if (mime?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                var data = await BoundedBase64Async(stream, ImageLimit, ct);
                if (data.Length == 0) throw new IOException("Venice returned an empty image.");
                return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = mime[6..], Data = [new() { B64Json = data }] };
            }
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if ((String(raw, "format") ?? String(raw, "output_format")) is { Length: > 0 } returned) format = ImageFormat(returned);
            var images = Array(Property(raw, "images")).Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).Where(value => value.Length > 0).ToArray();
            using var assets = CreateClient(Assets);
            if (images.Length == 0)
            {
                var native = CompatibleImageGeneration.ReadResult(SafeResult(raw, key), Id, format, wrapProviderMetadata: true);
                await CompatibleImageGeneration.InlineImagesAsync(assets, native, ct);
                return native;
            }
            var result = new OpenAIImagesResponse { Created = ProviderModelJson.ReadCreated(raw) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                OutputFormat = format, Data = [], AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(Id, SafeMediaResult(raw, key, images)), Json) } };
            var remaining = ImageLimit;
            foreach (var image in images)
            {
                string data;
                if (Uri.TryCreate(image, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                {
                    var downloaded = await PublicMediaDelivery.DownloadAsync(assets, image, "image/" + format, remaining, ct);
                    data = downloaded.Data;
                    result.OutputFormat = downloaded.Mime[6..];
                }
                else if (image.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                {
                    var comma = image.IndexOf(',');
                    if (comma <= 0 || !image.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw new JsonException("Invalid Venice image data URL.");
                    data = image[(comma + 1)..];
                    result.OutputFormat = image[11..(comma - 7)];
                }
                else data = image;
                remaining -= data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
                if (remaining < 0 || data.Length == 0) throw new IOException("Invalid or oversized Venice image output.");
                result.Data.Add(new() { B64Json = data });
            }
            return result;
        }
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);
    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), edit: true, ct);

    private static readonly HashSet<string> VideoFields = new(NativeVideoMedia.Controls, StringComparer.OrdinalIgnoreCase)
        { "queue", "retrieve", "delete_media_on_completion", "queue_id", "poll_interval_seconds", "poll_timeout_minutes", "poll_max_attempts" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ReadScoped(Id, request.ProviderOptions, NativeVideoMedia.Controls);
        if (fields.Remove("queue", out var queue))
        {
            if (queue.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Venice queue options must be an object.");
            fields = ReadFlat(Id, queue.EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value), VideoFields);
        }
        else fields = ReadFlat(Id, fields, VideoFields);
        Set(fields, "model", request.Model);
        if (!string.IsNullOrWhiteSpace(request.Prompt)) Set(fields, "prompt", request.Prompt);
        if (!fields.ContainsKey("prompt")) throw new ProviderRequestException("Venice video requires a prompt.");
        var warnings = new List<object>();
        if (!fields.ContainsKey("duration") && request.Duration is { } duration)
        {
            if (!double.IsFinite(duration) || duration <= 0) throw new ProviderRequestException("Venice video duration must be positive.");
            Set(fields, "duration", duration <= 5 ? "5s" : "10s");
            if (duration is not (5 or 10)) warnings.Add(new { type = "clamped", feature = "duration" });
        }
        if (!fields.ContainsKey("duration")) throw new ProviderRequestException("Venice video requires a duration.");
        if (request.Resolution is { } resolution) NativeVideoMedia.Default(fields, "resolution", resolution);
        if (request.AspectRatio is { } ratio) NativeVideoMedia.Default(fields, "aspect_ratio", ratio);
        if (request.Image is { } input)
        {
            var family = NativeVideoMedia.Family(input) ?? "image";
            NativeVideoMedia.Default(fields, family + "_url", NativeVideoMedia.Input(input, family, allowInline: true));
        }
        foreach (var (value, feature) in new (object?, string)[] { (request.Seed, "seed"), (request.Fps, "fps"), (request.N is > 1 ? request.N : null, "n"),
            (request.InputReferences?.Any() == true ? true : null, "inputReferences"), (request.FrameImages?.Any() == true ? true : null, "frameImages"), (request.GenerateAudio, "generateAudio") })
            if (value is not null) warnings.Add(new { type = "unsupported", feature });
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "video/queue", fields, Bearer(key), headers, Json, ct);
        var id = String(raw, "queue_id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("Invalid Venice video queue ID.");
        var model = String(raw, "model") ?? request.Model;
        var download = String(raw, "download_url");
        var operation = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoQueue(id!, model, download), Json));
        return new() { Operation = operation, Warnings = warnings, ProviderMetadata = Metadata(Id, SafeResult(raw, key, download)),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (operation.Length is 0 or > 8192) throw new ProviderRequestException("Invalid Venice video operation.");
        VideoQueue? queue;
        try { queue = JsonSerializer.Deserialize<VideoQueue>(WebEncoders.Base64UrlDecode(operation), Json); }
        catch (Exception ex) when (ex is FormatException or JsonException) { throw new ProviderRequestException("Invalid Venice video operation."); }
        if (queue is null || !NativeVideoMedia.ValidId(queue.Id) || string.IsNullOrWhiteSpace(queue.Model)) throw new ProviderRequestException("Invalid Venice video operation.");
        var key = ApiKey();
        using var client = CreateClient();
        using var poll = await SendAsync(client, HttpMethod.Post, "video/retrieve", JsonContent.Create(new
        { model = queue.Model, queue_id = queue.Id, delete_media_on_completion = false }, options: Json), "Bearer", key, headers, ct);
        var mime = poll.Content.Headers.ContentType?.MediaType;
        var response = new HeaderResponseData { ModelId = queue.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(poll) };
        VideoOperationCompletedResult completed;
        JsonElement? retrieve = null;
        if (mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true)
        {
            await using var stream = await poll.Content.ReadAsStreamAsync(ct);
            var data = await BoundedBase64Async(stream, NativeVideoMedia.InlineLimit, ct);
            if (data.Length == 0) throw new IOException("Venice returned an empty video.");
            completed = NativeVideoMedia.Completed(data, mime);
        }
        else
        {
            var raw = await NativeHttp.ReadAsync<JsonElement>(poll, Json, ct);
            var url = String(raw, "video_url") ?? String(raw, "url") ?? String(raw, "download_url");
            retrieve = SafeResult(raw, key, url);
            var status = String(raw, "status")?.ToLowerInvariant();
            if (status is "processing" or "queued" or "in_progress") return new VideoOperationPendingResult { Response = response, ProviderMetadata = Metadata(Id, retrieve) };
            if (status is "failed" or "error" or "cancelled" or "canceled") return new VideoOperationErrorResult
            { Error = NativeVideoMedia.Failure(raw, key, $"Venice video {status}."), Response = response, ProviderMetadata = Metadata(Id, retrieve) };
            if (url is null && status == "completed") url = queue.DownloadUrl;
            if (url is null) throw new JsonException("Venice video retrieval returned no video.");
            using var assets = CreateClient(Assets);
            completed = await NativeVideoMedia.DownloadAsync(assets, url, null, ct);
        }

        var cleanupSucceeded = false;
        JsonElement? cleanup = null;
        try
        {
            using var release = await SendAsync(client, HttpMethod.Post, "video/complete", JsonContent.Create(new
                { model = queue.Model, queue_id = queue.Id }, options: Json), "Bearer", key, headers, ct);
            cleanupSucceeded = true;
            if (release.Content.Headers.ContentType?.MediaType == "application/json")
                cleanup = SafeResult(await NativeHttp.ReadAsync<JsonElement>(release, Json, ct), key);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException) { }
        completed.Response = response;
        completed.ProviderMetadata = Metadata(Id, new { queue_id = queue.Id, status = "COMPLETED", retrieve, cleanup = new { success = cleanupSucceeded, response = cleanup } });
        return completed;
    }

    private sealed record VideoQueue(string Id, string Model, string? DownloadUrl);
}
