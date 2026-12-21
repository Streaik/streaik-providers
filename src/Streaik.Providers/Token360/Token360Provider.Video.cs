using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class Token360Provider : IVideoProvider
{
    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("A video prompt is required.");
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, NativeVideoMedia.Controls);
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "prompt", request.Prompt);
        if (request.Duration is { } duration) NativeMediaOptions.Set(fields, "duration", duration);
        if (request.Resolution is { Length: > 0 } resolution) NativeMediaOptions.Set(fields, "resolution", resolution);
        if (request.AspectRatio is { Length: > 0 } ratio) NativeMediaOptions.Set(fields, "aspect_ratio", ratio);
        if (request.GenerateAudio is { } audio) NativeMediaOptions.Set(fields, "generate_audio", audio);
        if (request.Seed is { } seed) NativeMediaOptions.Set(fields, "seed", seed);
        if (request.Fps is { } fps) NativeMediaOptions.Set(fields, "fps", fps);
        if (request.N is { } count) NativeMediaOptions.Set(fields, "sample_count", count);
        var frames = request.FrameImages?.ToArray() ?? [];
        if (frames.Length == 0 && request.Image is { } image) frames = [new() { FrameType = "first_frame", Image = image }];
        if (frames.Length > 0) NativeMediaOptions.Set(fields, "frame_images", frames.Select(frame =>
            new { type = "image_url", frame_type = frame.FrameType, image_url = new { url = NativeVideoMedia.Input(frame.Image, "image", true) } }).ToArray());
        if (request.InputReferences?.Select(file =>
            {
                var family = NativeVideoMedia.Family(file) ?? "image";
                return new Dictionary<string, object> { ["type"] = family + "_url", [family + "_url"] = new { url = NativeVideoMedia.Input(file, family, true) } };
            }).ToArray() is { Length: > 0 } references) NativeMediaOptions.Set(fields, "input_references", references);

        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "videos", JsonContent.Create(fields, options: Json), "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var id = String(body, "id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("Token360 returned an invalid video ID.");
        return new()
        {
            Operation = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id!, request.Model), Json)),
            ProviderMetadata = VideoMetadata(body, key),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ReadJob(operation);
        var key = ApiKey();
        using var client = CreateClient();
        var path = $"videos/{job.Id}";
        using var poll = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(poll, Json, ct);
        var status = String(body, "status")?.ToLowerInvariant();
        var metadata = VideoMetadata(body, key);
        var response = new HeaderResponseData { ModelId = String(body, "model") ?? job.Model, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(poll) };
        if (status is "failed" or "error" or "cancelled" or "canceled")
            return new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(body, key, "Token360 video generation failed."), ProviderMetadata = metadata, Response = response };
        if (status is not ("completed" or "succeeded" or "success"))
            return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };

        using var content = await SendAsync(client, HttpMethod.Get, path + "/content?format=binary", null, "Bearer", key, headers, ct);
        var mime = content.Content.Headers.ContentType?.MediaType;
        if (mime is not (null or "application/octet-stream") && !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            throw new JsonException("Token360 returned an unexpected video content type.");
        await using var stream = await content.Content.ReadAsStreamAsync(ct);
        var result = NativeVideoMedia.Completed(await BoundedBase64Async(stream, NativeVideoMedia.InlineLimit, ct),
            mime is null or "application/octet-stream" ? VideoMime(body) : mime);
        result.ProviderMetadata = metadata;
        response.Headers = NativeHttp.SafeResponseMetadataHeaders(content);
        result.Response = response;
        return result;
    }

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement body, string key)
        => NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(body, key,
            new[] { String(body, "video_url"), String(body, "url") }.OfType<string>()));

    private static string VideoMime(JsonElement body)
        => Uri.TryCreate(String(body, "video_url") ?? String(body, "url"), UriKind.Absolute, out var url)
            ? Path.GetExtension(url.AbsolutePath).ToLowerInvariant() switch { ".webm" => "video/webm", ".mov" => "video/quicktime", _ => "video/mp4" }
            : "video/mp4";

    private static VideoJob ReadJob(string operation)
    {
        try
        {
            if (operation.Length <= 4096 && JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(operation), Json) is { } job
                && NativeVideoMedia.ValidId(job.Id) && !string.IsNullOrWhiteSpace(job.Model)) return job;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or JsonException) { }
        throw new ProviderRequestException("Invalid Token360 video operation.");
    }

    private sealed record VideoJob(string Id, string Model);
}
