using System.Globalization;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AI302Provider
{
    private const int ImageLimit = 25 * 1024 * 1024;
    private const int VideoLimit = 32 * 1024 * 1024;
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "size", "n", "stream", "partial_images", "response_format", "images", "mask", "key" };
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "key" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.OutputFormat, request.AdditionalProperties, null, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.OutputFormat, request.AdditionalProperties, request, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, int? n, string? format,
        IReadOnlyDictionary<string, JsonElement>? options, OpenAIImageEditRequest? edit, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var payload = NativeMediaOptions.Read(Id, options, ImageFields);
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "prompt", prompt);
        if (size?.Split(['x', 'X', ':', '*']) is [var w, var h] && int.TryParse(w, out var width) && int.TryParse(h, out var height)
            && width > 0 && height > 0)
        {
            NativeMediaOptions.Set(payload, "width", width);
            NativeMediaOptions.Set(payload, "height", height);
        }
        var warnings = new List<object>();
        if (n is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (edit is not null)
        {
            if ((edit.ImageFiles?.Length ?? 0) + (edit.Images?.Length ?? 0) > 1)
                warnings.Add(new { type = "unsupported", feature = "files", details = "302.AI uses the first input image." });
            var image = edit.ImageFiles?.FirstOrDefault() is { } file ? await CompatibleImageGeneration.DataImageAsync(file, ct)
                : edit.Images?.FirstOrDefault()?.ImageUrl;
            if (string.IsNullOrWhiteSpace(image)) throw new ProviderRequestException("302.AI requires an image upload or image URL.");
            NativeMediaOptions.Set(payload, "image", ImageInput(image));
            var mask = edit.MaskFile is { } maskFile ? await CompatibleImageGeneration.DataImageAsync(maskFile, ct) : edit.Mask?.ImageUrl;
            if (!string.IsNullOrWhiteSpace(mask)) NativeMediaOptions.Set(payload, "mask_image", ImageInput(mask));
            else if (edit.Mask is not null) throw new ProviderRequestException("302.AI masks require an upload or image URL.");
        }

        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "302/v2/image/generate", payload, Bearer(key), headers, Json, ct);
        var urls = Array(Property(raw, "image_urls")).Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()!).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        if (urls.Length == 0 && String(raw, "image_url") is { Length: > 0 } single) urls = [single];
        var images = new List<OpenAIImageData>();
        using var assets = CreateClient(Assets);
        foreach (var url in urls)
        {
            string data, mime;
            if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                var split = url.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
                if (split < 0 || url.Length - split - 8 > (ImageLimit + 2L) / 3 * 4) throw new JsonException("302.AI returned invalid inline image data.");
                mime = url[5..split];
                try { data = Convert.ToBase64String(Convert.FromBase64String(url[(split + 8)..])); }
                catch (FormatException) { throw new JsonException("302.AI returned invalid inline image data."); }
            }
            else
            {
                var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
                var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
                { ".jpg" or ".jpeg" => "jpeg", ".webp" => "webp", ".gif" => "gif", _ => format ?? "png" };
                (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, $"image/{fallback}", ImageLimit, ct);
            }
            if (data.Length == 0 || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new IOException("302.AI returned no usable image.");
            images.Add(new() { B64Json = data });
            format = mime[6..];
        }
        if (images.Count == 0) throw new JsonException("302.AI returned no image URLs.");
        var additional = new Dictionary<string, JsonElement>
        { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(raw, key, "image_url", "image_urls"), Json) };
        if (warnings.Count > 0) additional["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = images, OutputFormat = format, AdditionalProperties = additional };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "prompt", request.Prompt);
        if (body.TryGetValue("image", out var images) && images.ValueKind == JsonValueKind.Array)
            NativeMediaOptions.Set(body, "image", images.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => ImageInput(value.GetString()!)).ToArray());
        else if (request.Image is { } image)
            NativeMediaOptions.Set(body, "image", ImageInput(image.GetDataOrUrl(), image.MediaType));
        if (body.TryGetValue("end_image", out var endImage) && endImage.ValueKind == JsonValueKind.String)
            NativeMediaOptions.Set(body, "end_image", ImageInput(endImage.GetString()!));
        if (request.Duration is { } duration) NativeMediaOptions.Set(body, "duration", duration);
        if (request.Resolution is { } resolution) NativeMediaOptions.Set(body, "resolution", resolution);
        if (request.AspectRatio is { } ratio) NativeMediaOptions.Set(body, "aspect_ratio", ratio);
        if (request.Fps is { } fps) NativeMediaOptions.Set(body, "fps", fps.ToString(CultureInfo.InvariantCulture));

        var path = "302/v2/video/create";
        if (body.Remove("webhook", out var webhook))
        {
            if (webhook.ValueKind != JsonValueKind.String || !Uri.TryCreate(webhook.GetString(), UriKind.Absolute, out var callback)
                || callback.Scheme != "https" || callback.UserInfo.Length != 0)
                throw new ProviderRequestException("302.AI video webhook requires an HTTPS URL.");
            path += $"?webhook={Uri.EscapeDataString(callback.AbsoluteUri)}";
        }
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, path, body, Bearer(key), headers, Json, ct);
        var task = Property(raw, "task_id");
        var id = task.ValueKind == JsonValueKind.Number ? task.GetRawText() : String(raw, "task_id");
        if (!ValidOperation(id)) throw new JsonException("302.AI returned no valid video task ID.");
        return new() { Operation = id!, ProviderMetadata = Metadata(raw, key), Response = new()
            { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
                .Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidOperation(operation)) throw new ProviderRequestException("Invalid 302.AI video operation.");
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, $"302/v2/video/fetch/{Uri.EscapeDataString(operation)}", null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var status = String(raw, "status")?.ToLowerInvariant();
        VideoOperationStatusResult result;
        if (status is "failed" or "error" or "cancelled" or "canceled")
            result = new VideoOperationErrorResult { Error = $"302.AI video task ended with status '{status}'." };
        else if (status is not ("completed" or "success" or "succeeded")) result = new VideoOperationPendingResult();
        else if ((String(raw, "video_url") ?? String(Property(Property(raw, "raw_response"), "file"), "download_url")) is not { Length: > 0 } url)
            result = new VideoOperationErrorResult { Error = "302.AI completed the video without a result URL." };
        else
        {
            using var assets = CreateClient(Assets);
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
            { ".webm" => "video/webm", ".mov" => "video/quicktime", _ => "video/mp4" };
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, fallback, VideoLimit, ct);
            if (data.Length == 0 || !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new IOException("302.AI returned no usable video.");
            result = new VideoOperationCompletedResult { Videos = [new() { Type = "base64", MediaType = mime, Data = data }] };
        }
        result.ProviderMetadata = Metadata(raw, key);
        result.Response = new() { Timestamp = DateTime.UtcNow, ModelId = String(raw, "model") ?? Id, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        return result;
    }

    private static bool ValidOperation(string? id) => id is { Length: > 0 and <= 256 } && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
