using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ZebracatProvider
{
    private const string OperationPrefix = "zcv1_";
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "stream", "response_format", "partial_images", "files", "mask", "aspect_ratio", "aspectRatio", "seed" };
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "idea", "script", "url", "stream", "operation", "task_id" };

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(string.Equals(model, ImageModel, StringComparison.OrdinalIgnoreCase));

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, [], headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        // Gateway image adapters pass reference-assisted requests here. Zebracat still calls its generation endpoint.
        if (request.Mask is not null || request.MaskFile is not null || request.ImageFiles?.Length > 0
            || request.Images is not { Length: > 0 } references || references.Any(reference => !IsReferenceUrl(reference.ImageUrl)))
            throw new ProviderRequestException("Zebracat accepts public HTTP(S) image references, not masks, file IDs, or inline images.", 422);
        return GenerateImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties,
            references.Select(reference => reference.ImageUrl!).ToArray(), headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeMediaOptions.CompletedImage(await GenerateImageAsync(request, headers, ct), edit: false);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeMediaOptions.CompletedImage(await EditImageAsync(request, headers, ct), edit: true);
    }

    private async Task<OpenAIImagesResponse> GenerateImageAsync(string model, string prompt, string? size, int? count,
        Dictionary<string, JsonElement>? options, string[] references, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!await IsImageModelAsync(model, ct)) throw new ProviderRequestException("Unsupported Zebracat image model.", 422);
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Zebracat requires an image prompt.");

        var payload = NativeMediaOptions.Read(Id, options, ImageFields);
        NativeMediaOptions.Set(payload, "prompt", prompt);
        if (size is { Length: > 0 } && !payload.ContainsKey("width") && !payload.ContainsKey("height"))
        {
            var dimensions = size.Split(['x', 'X'], StringSplitOptions.TrimEntries);
            if (dimensions.Length == 2 && int.TryParse(dimensions[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width)
                && int.TryParse(dimensions[1], NumberStyles.None, CultureInfo.InvariantCulture, out var height) && width > 0 && height > 0)
            {
                NativeMediaOptions.Set(payload, "width", width);
                NativeMediaOptions.Set(payload, "height", height);
            }
        }
        if (references.Length > 0 && !payload.ContainsKey("images")) NativeMediaOptions.Set(payload, "images", references);
        if (payload.TryGetValue("images", out var nativeImages) && (nativeImages.ValueKind != JsonValueKind.Array
            || nativeImages.EnumerateArray().Any(image => image.ValueKind != JsonValueKind.String || !IsReferenceUrl(image.GetString()))))
            throw new ProviderRequestException("Zebracat images must be a list of public HTTP(S) URLs.", 422);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "generate_image", payload, key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var url = String(raw, "src") ?? throw new JsonException("Zebracat returned no image URL.");
        var extension = Path.GetExtension(PublicMediaDelivery.RequirePublicHttpsUri(url).AbsolutePath).ToLowerInvariant();
        var fallback = extension switch { ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/png" };
        using var assets = clients.CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, fallback, 20 * 1024 * 1024, ct);
        if (data.Length == 0 || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Zebracat did not return an image asset.");
        var metadata = ProviderMetadataFields(NativeMediaOptions.SafeResult(raw, key, url));
        if (count is > 1) metadata["warnings"] = JsonSerializer.SerializeToElement(new[] { Unsupported("n") }, Json);
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = mime == "image/svg+xml" ? "svg" : mime[6..],
            Data = [new() { B64Json = data }], AdditionalProperties = metadata };
    }

    internal static bool IsVideoModel(string model) => model.ToLowerInvariant() is "idea" or "script" or "blog";

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsVideoModel(request.Model)) throw new ProviderRequestException("Unsupported Zebracat video model.", 422);
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("Zebracat requires a video prompt.");
        var model = request.Model.ToLowerInvariant();
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        NativeMediaOptions.Set(payload, model == "blog" ? "url" : model, request.Prompt);
        if (request.Duration is { } duration && !payload.ContainsKey("duration")) NativeMediaOptions.Set(payload, "duration", duration);
        if (!string.IsNullOrWhiteSpace(request.AspectRatio) && !payload.ContainsKey("aspect_ratio"))
            NativeMediaOptions.Set(payload, "aspect_ratio", request.AspectRatio.Trim().ToLowerInvariant() switch
            { "9:16" or "vertical" => "vertical", "1:1" or "square" => "square", "16:9" or "horizontal" => "horizontal", _ => request.AspectRatio });
        if (!payload.ContainsKey("should_render")) NativeMediaOptions.Set(payload, "should_render", true);
        if (!payload.TryGetValue("language", out var language) || language.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(language.GetString()))
            throw new ProviderRequestException("Zebracat requires providerOptions.zebracat.language.");
        if (!payload.TryGetValue("duration", out var length) || length.ValueKind == JsonValueKind.Null)
            throw new ProviderRequestException("Zebracat requires a video duration.");

        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(Unsupported("fps"));
        if (request.N is > 1) warnings.Add(Unsupported("n"));
        if (request.Seed is not null) warnings.Add(Unsupported("seed"));
        if (!string.IsNullOrWhiteSpace(request.Resolution)) warnings.Add(Unsupported("resolution"));
        if (request.Image is not null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true)
            warnings.Add(Unsupported("image_references"));

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, $"video/{model}", payload, key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var taskId = String(raw, "task_id");
        if (!ValidTaskId(taskId)) throw new JsonException("Zebracat returned no valid video task ID.");
        var operation = OperationPrefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(taskId!, model), Json));
        return new() { Operation = operation, Warnings = warnings,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key)), Response = ResponseInfo(model, response) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = DecodeOperation(operation);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Get, $"video/status?task_id={Uri.EscapeDataString(job.TaskId)}", null, key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var info = ResponseInfo(job.Model, response);
        var url = String(raw, "video_url");
        var metadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key, url));
        var state = String(raw, "status")?.ToLowerInvariant() ?? throw new JsonException("Zebracat returned no video status.");
        if (state is "failed" or "avatar_render_failed" or "render_failed" or "cancelled" or "canceled")
            return Error(ProviderErrorText.Sanitize(String(raw, "error"), [key]) ?? $"Zebracat video job {state}.");
        if (state != "completed") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = info };
        if (string.IsNullOrWhiteSpace(url)) return Error("Zebracat completed the task without a video URL.");

        using var assets = clients.CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, "video/mp4", 64 * 1024 * 1024, ct);
        if (data.Length == 0 || !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) return Error("Zebracat did not return a video asset.");
        return new VideoOperationCompletedResult { ProviderMetadata = metadata, Response = info, Videos = [new() { Type = "base64", Data = data, MediaType = mime }] };

        VideoOperationErrorResult Error(string text) => new() { Error = text, ProviderMetadata = metadata, Response = info };
    }

    private static bool IsReferenceUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var url)
        && url.Scheme is "http" or "https" && url.Host.Length > 0 && url.UserInfo.Length == 0;
    private static bool ValidTaskId(string? value) => value is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    private static object Unsupported(string feature) => new { type = "unsupported", feature };
    private static HeaderResponseData ResponseInfo(string model, HttpResponseMessage response)
        => new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };

    private static VideoJob DecodeOperation(string operation)
    {
        if (operation.Length <= 4096 && operation.StartsWith(OperationPrefix, StringComparison.Ordinal))
        {
            try
            {
                var job = JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(operation[OperationPrefix.Length..]), Json);
                if (job is { Model: { Length: > 0 } model } && IsVideoModel(model) && ValidTaskId(job.TaskId)) return job;
            }
            catch (Exception error) when (error is FormatException or JsonException) { }
        }
        throw new ProviderRequestException("Invalid Zebracat video operation.");
    }

    private sealed record VideoJob(string TaskId, string Model);
}
