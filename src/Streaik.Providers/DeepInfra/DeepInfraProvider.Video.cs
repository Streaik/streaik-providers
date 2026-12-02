using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.DeepInfra;

internal sealed partial class DeepInfraProvider : IVideoProvider
{
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "extra_body", "extraBody", "inputReferences", "frameImages" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        var scoped = request.ProviderOptions?.GetValueOrDefault(Id) ?? default;
        var extra = Property(scoped, "extra_body");
        if (extra.ValueKind == JsonValueKind.Undefined) extra = Property(scoped, "extraBody");
        if (extra.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (extra.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("DeepInfra extra_body must be an object.");
            foreach (var (name, value) in NativeMediaOptions.Read(Id, extra.EnumerateObject().ToDictionary(p => p.Name, p => p.Value), VideoControls))
                payload.TryAdd(name, value);
        }
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        Alias("negativePrompt", "negative_prompt"); Alias("aspectRatio", "aspect_ratio"); Alias("resolution", "size");
        Alias("duration", "seconds"); Alias("imageUrl", "image_url");
        if (request.AspectRatio is { } ratio) NativeMediaOptions.Set(payload, "aspect_ratio", ratio);
        if (request.Resolution is { } size) NativeMediaOptions.Set(payload, "size", size);
        if (request.Duration is { } seconds) NativeMediaOptions.Set(payload, "seconds", seconds);
        if (request.Seed is { } seed) NativeMediaOptions.Set(payload, "seed", seed);
        var warnings = new List<object>();
        if (request.Image is { } image)
        {
            if (payload.ContainsKey("image_url")) warnings.Add(new { type = "ignored", feature = "image", details = "The provider image_url takes precedence." });
            else if (image.Data is not { Length: > 0 } data) throw new ProviderRequestException("DeepInfra video image data is required.");
            else NativeMediaOptions.Set(payload, "image_url", data.StartsWith("data:", StringComparison.Ordinal) ? data : $"data:{image.MediaType ?? "image/png"};base64,{data}");
        }
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.InputReferences?.Any() == true) warnings.Add(new { type = "unsupported", feature = "inputReferences" });
        if (request.FrameImages?.Any() == true) warnings.Add(new { type = "unsupported", feature = "frameImages" });

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "v1/videos", payload, Bearer(ApiKey()), headers, Json, ct);
        var operation = String(body, "id");
        if (!ValidVideoId(operation)) throw new JsonException("Missing or invalid DeepInfra video ID.");
        return new() { Operation = operation!, Warnings = warnings, ProviderMetadata = VideoMetadata(body),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = SafeHeaders(upstream) } };

        void Alias(string from, string to) { if (payload.Remove(from, out var field)) payload.TryAdd(to, field); }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidVideoId(operation)) throw new ProviderRequestException("Invalid DeepInfra video ID.");
        var path = $"v1/videos/{Uri.EscapeDataString(operation)}";
        using var client = CreateClient();
        var key = ApiKey();
        using var upstream = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var status = String(body, "status")?.ToLowerInvariant();
        VideoOperationStatusResult result;
        if (status is "completed" or "succeeded" or "success" or "done")
        {
            var videos = await VideoOutputsAsync(client, key, path, body, headers, ct);
            result = new VideoOperationCompletedResult { Videos = videos };
        }
        else if (status is "failed" or "error" or "cancelled" or "canceled")
        {
            var message = String(body, "error") ?? String(Property(body, "error"), "message") ?? String(body, "message") ?? String(body, "detail");
            result = new VideoOperationErrorResult { Error = ProviderErrorText.Sanitize(message, [key]) ?? $"DeepInfra video {status}." };
        }
        else result = new VideoOperationPendingResult();
        result.ProviderMetadata = VideoMetadata(body);
        result.Response = new() { ModelId = String(body, "model") ?? "", Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        return result;
    }

    private async Task<List<VideoOperationVideoData>> VideoOutputsAsync(HttpClient client, string key, string path, JsonElement body,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        const int maxBytes = 25 * 1024 * 1024;
        var field = Property(body, "data");
        IEnumerable<JsonElement> entries = field.ValueKind switch { JsonValueKind.Array => Array(field), JsonValueKind.Undefined or JsonValueKind.Null => [body], _ => [field] };
        var videos = new List<VideoOperationVideoData>();
        using var delivery = CreateClient(Assets);
        foreach (var entry in entries.Take(10))
        {
            var value = entry.ValueKind == JsonValueKind.String ? entry.GetString()
                : FirstString(entry, "b64_json", "base64", "video_base64", "videoBase64", "data", "url", "video_url", "videoUrl", "output_url", "outputUrl");
            if (string.IsNullOrWhiteSpace(value)) continue;
            var format = FirstString(entry, "mime_type", "mimeType", "media_type", "mediaType", "content_type", "contentType", "format");
            var fallback = format switch { "webm" or "video/webm" => "video/webm", "mov" or "video/quicktime" => "video/quicktime", _ => "video/mp4" };
            var (data, mime) = await InlineMediaAsync(delivery, value, fallback, maxBytes, ct);
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        if (videos.Count > 0) return videos;
        using var upstream = await SendAsync(client, HttpMethod.Get, path + "/content", null, "Bearer", key, headers, ct);
        var type = upstream.Content.Headers.ContentType?.MediaType;
        if (type is null or "application/octet-stream") type = "video/mp4";
        if (!type.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new JsonException("DeepInfra did not return video content.");
        await using var stream = await upstream.Content.ReadAsStreamAsync(ct);
        return [new() { Type = "base64", Data = await BoundedBase64Async(stream, maxBytes, ct), MediaType = type }];
    }

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement body)
    {
        var job = ToObject(body);
        // Public metadata carries diagnostics, not duplicate media, signed download URLs, or raw error objects.
        foreach (var name in new[] { "data", "b64_json", "base64", "video_base64", "videoBase64", "url", "video_url", "videoUrl", "output_url", "outputUrl", "error", "message", "detail" }) job.Remove(name);
        return NativeMediaOptions.Metadata(Id, job);
    }

    private static bool ValidVideoId(string? id) => id is { Length: > 0 and <= 256 } && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static string? FirstString(JsonElement item, params string[] names) => names.Select(name => String(item, name)).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
}
