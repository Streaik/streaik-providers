using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class ElizaProvider
{
    private static readonly HashSet<string> ImageControls = Fields("model", "prompt", "n", "size", "files", "images", "mask", "stream", "partial_images", "response_format", "seed");
    private static readonly HashSet<string> VideoControls = Fields("model", "prompt", "stream");

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.N, request.Size, request.Style, request.AdditionalProperties, null, [], headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var warnings = new List<object>();
        if (request.Mask is not null || request.MaskFile is not null) warnings.Add(new { type = "unsupported", feature = "mask" });
        if ((request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0) > 1)
            warnings.Add(new { type = "unsupported", feature = "files", details = "Eliza accepts one source image." });
        string? input = request.Images?.FirstOrDefault()?.ImageUrl;
        if (input is null && request.ImageFiles?.FirstOrDefault() is { } file)
        {
            await using var stream = file.OpenReadStream();
            var mime = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(file.ContentType, out var contentType)
                && contentType.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true ? contentType.MediaType : "image/png";
            input = $"data:{mime};base64,{await BoundedBase64Async(stream, MediaLimit, ct)}";
        }
        var options = Read(Id, request.AdditionalProperties, ImageControls);
        if (input is null && !options.Keys.Any(field => field.Equals("sourceImage", StringComparison.OrdinalIgnoreCase)
            || field.Equals("source_image", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("Eliza image editing requires an image URL or a file.", 422);
        return await ImageAsync(request.Model, request.Prompt, request.N, request.Size, null, request.AdditionalProperties, input, warnings, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, int? n, string? size, string? style,
        IReadOnlyDictionary<string, JsonElement>? options, string? input, List<object> warnings, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var payload = Read(Id, options, ImageControls);
        var ratio = Take(payload, "aspect_ratio", "aspectRatio") ?? "1:1";
        if (ratio is not ("1:1" or "16:9" or "9:16" or "4:3" or "3:4" or "21:9" or "9:21"))
        {
            warnings.Add(new { type = "unsupported", feature = "aspectRatio", details = "Using 1:1." });
            ratio = "1:1";
        }
        var nativeCount = Take(payload, "numImages", "num_images");
        var count = n ?? (int.TryParse(nativeCount, out var value) ? value : 1);
        if (count is < 1 or > 4) warnings.Add(new { type = "adjusted", feature = "numImages", requested = count, actual = Math.Clamp(count, 1, 4) });
        if (size is not null) warnings.Add(new { type = "unsupported", feature = "size", details = "Eliza uses aspectRatio instead." });
        if (Read(Id, options, Fields()).ContainsKey("seed")) warnings.Add(new { type = "unsupported", feature = "seed" });
        if ((Take(payload, "stylePreset", "style_preset") ?? style) is { Length: > 0 } preset) Set(payload, "stylePreset", preset);
        if ((Take(payload, "sourceImage", "source_image") ?? input) is { Length: > 0 } source) Set(payload, "sourceImage", source);
        Set(payload, "prompt", prompt);
        Set(payload, "model", model);
        Set(payload, "aspectRatio", ratio);
        Set(payload, "numImages", Math.Clamp(count, 1, 4));

        using var client = CreateClient();
        var root = await NativeHttp.PostAsync<object, JsonElement>(client, "v1/generate-image", payload, Bearer(key), headers, Json, ct);
        var (assets, safe) = await ReadAssetsAsync(root, Array(Property(root, "images")), "image", key, ct);
        return new()
        {
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Data = assets.Select(asset => new OpenAIImageData { B64Json = asset.Data }).ToList(),
            OutputFormat = assets[0].Mime["image/".Length..],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [Id] = safe }, Json),
                ["warnings"] = JsonSerializer.SerializeToElement(warnings, Json) }
        };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var model = string.IsNullOrWhiteSpace(request.Model) ? DefaultVideoModel : request.Model;
        var payload = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(payload, "prompt", request.Prompt);
        Set(payload, "model", model);
        using var client = CreateClient();
        var root = await NativeHttp.PostAsync<object, JsonElement>(client, "v1/generate-video", payload, Bearer(key), headers, Json, ct);
        var items = Property(root, "video") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } video
            ? Array(Property(root, "videos")).Prepend(video) : Array(Property(root, "videos"));
        var (assets, safe) = await ReadAssetsAsync(root, items, "video", key, ct);
        var warnings = new List<object>();
        Warn(request.Resolution is not null, "resolution");
        Warn(request.AspectRatio is not null, "aspectRatio");
        Warn(request.Duration is not null, "duration");
        Warn(request.Fps is not null, "fps");
        Warn(request.Seed is not null, "seed");
        Warn(request.N > 1, "n");
        Warn(request.Image is not null, "image");
        Warn(request.FrameImages?.Any() == true, "frameImages");
        Warn(request.InputReferences?.Any() == true, "inputReferences");
        Warn(request.GenerateAudio is not null, "generateAudio");
        var result = new VideoOperationCompletedResult
        {
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = String(root, "model") ?? model },
            ProviderMetadata = new() { [Id] = safe }, Warnings = warnings,
            Videos = assets.Select(asset => new VideoOperationVideoData { Type = "base64", Data = asset.Data, MediaType = asset.Mime }).ToArray()
        };
        var operation = videoResults.Add(key, result, safe.GetRawText().Length + assets.Sum(asset => asset.Data.Length));
        return new() { Operation = operation, Response = result.Response, ProviderMetadata = result.ProviderMetadata, Warnings = warnings };

        void Warn(bool supplied, string feature) { if (supplied) warnings.Add(new { type = "unsupported", feature }); }
    }

    public Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<VideoOperationStatusResult>(videoResults.Find(ApiKey(), operation));
    }

    private async Task<(List<(string Data, string Mime)> Assets, JsonElement Metadata)> ReadAssetsAsync(
        JsonElement root, IEnumerable<JsonElement> items, string type, string key, CancellationToken ct)
    {
        var assets = new List<(string Data, string Mime)>();
        var urls = new HashSet<string>(StringComparer.Ordinal);
        using var delivery = CreateClient(Assets);
        var remaining = MediaLimit;
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var mime = AssetMime(item, type);
            var value = item.ValueKind == JsonValueKind.String ? item.GetString() :
                String(item, type) ?? String(item, "b64_json") ?? String(item, "base64") ?? String(item, "data")
                ?? String(item, "url") ?? String(item, "video_url") ?? String(item, "videoUrl");
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = value.IndexOf(',');
                if (comma < 0 || !value[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                    throw new JsonException("Invalid Eliza asset data URL.");
                mime = value[5..(comma - ";base64".Length)];
                value = value[(comma + 1)..];
            }
            else if (Uri.TryCreate(value, UriKind.Absolute, out var url))
            {
                if (url.Query.Length > 0) urls.Add(value);
                (value, mime) = await PublicMediaDelivery.DownloadAsync(delivery, value, mime, remaining, ct);
            }
            if (!mime.StartsWith(type + "/", StringComparison.OrdinalIgnoreCase) || !Base64.IsValid(value.AsSpan(), out var size))
                throw new JsonException("Invalid Eliza media data.");
            if (size > remaining) throw new ProviderRequestException("Eliza media exceeds the gateway's inline size limit.", 413);
            remaining -= size;
            assets.Add((value, mime.ToLowerInvariant()));
        }
        if (assets.Count == 0) throw new JsonException($"Eliza returned no {type} data.");
        var safe = SafeResult(root, key);
        foreach (var url in urls) safe = SafeResult(safe, key, url);
        return (assets, safe);
    }

    private static string AssetMime(JsonElement item, string type)
    {
        var format = (String(item, "mimeType") ?? String(item, "mime_type") ?? String(item, "contentType")
            ?? String(item, "content_type") ?? String(item, "format"))?.ToLowerInvariant();
        if (format?.StartsWith(type + "/", StringComparison.Ordinal) == true) return format;
        return (type, format) switch
        {
            ("image", "jpg" or "jpeg") => "image/jpeg", ("image", "png") => "image/png", ("image", "gif") => "image/gif",
            ("video", "webm") => "video/webm", ("video", "mov") => "video/quicktime", ("video", "avi") => "video/x-msvideo",
            ("video", "m4v") => "video/x-m4v", ("video", _) => "video/mp4", _ => "image/webp"
        };
    }
}

// Eliza returns the result directly; keep it briefly for the existing start/poll contract.
internal sealed class ElizaVideoResults : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 128 * 1024 * 1024 });

    internal string Add(string key, VideoOperationCompletedResult result, long characters)
    {
        var operation = Guid.NewGuid().ToString("N");
        var cacheKey = Key(key, operation);
        cache.Set(cacheKey, result, new MemoryCacheEntryOptions { Size = 2 * characters + 1024, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) });
        if (!cache.TryGetValue(cacheKey, out _)) throw new ProviderRequestException("Eliza video result storage is full.", 503);
        return operation;
    }

    internal VideoOperationCompletedResult Find(string key, string operation)
        => Guid.TryParseExact(operation, "N", out _) && cache.TryGetValue<VideoOperationCompletedResult>(Key(key, operation), out var result) && result is not null
            ? result : throw new ProviderRequestException("Eliza video result was not found or has expired.", 404);

    private static (string, string) Key(string key, string operation) => (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))), operation);

    public void Dispose() => cache.Dispose();
}
