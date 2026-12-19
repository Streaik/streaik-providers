using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.RewindAI;

internal sealed partial class RewindAIProvider
{
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "image", "inputReferences", "frameImages" };
    private static readonly string[] VideoFields = ["video_url", "download_url", "content_url", "output_url", "url", "video", "output", "result", "data", "job"];

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("A video prompt is required.");
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "prompt", request.Prompt);
        if (request.Duration is { } seconds) NativeMediaOptions.Set(body, "duration", seconds.ToString(CultureInfo.InvariantCulture) + "s");
        SetIfPresent(body, "aspectRatio", request.AspectRatio);
        SetIfPresent(body, "resolution", request.Resolution);
        SetIfPresent(body, "seed", request.Seed);
        SetIfPresent(body, "n", request.N);
        SetIfPresent(body, "fps", request.Fps);
        SetIfPresent(body, "generateAudio", request.GenerateAudio);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, "videos/generate-async", body, Bearer(key), headers, Json, ct);
        var job = Text(raw, "id", "jobId", "job_id") ?? Text(Property(raw, "job"), "id", "jobId", "job_id");
        if (!NativeVideoMedia.ValidId(job)) throw new JsonException("RewindAI returned an invalid video job ID.");
        return new() { Operation = job!, ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key)),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders)
                .Where(header => header.Value is not null).ToDictionary(header => header.Key, header => header.Value!, StringComparer.OrdinalIgnoreCase) },
            Warnings = request.Image is not null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true
                ? [new { type = "unsupported", feature = "image", message = "RewindAI's video endpoint supports text-to-video only." }] : [] };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid RewindAI video operation.");
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, "jobs/" + Uri.EscapeDataString(operation), null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var job = Property(raw, "job");
        var status = (Text(raw, "status", "state") ?? Text(job, "status", "state"))?.ToLowerInvariant();
        var assets = VideoAssets(raw).DistinctBy(asset => asset.Value, StringComparer.Ordinal).ToArray();
        VideoOperationStatusResult result;
        if (status is "failed" or "error" or "cancelled" or "canceled")
        {
            var error = Text(raw, "error", "message", "error_message", "detail") ?? Text(Property(raw, "error"), "message", "detail")
                ?? Text(job, "error", "message", "error_message", "detail") ?? Text(Property(job, "error"), "message", "detail");
            result = new VideoOperationErrorResult { Error = ProviderErrorText.Sanitize(error, [key]) ?? "RewindAI video generation failed." };
        }
        else if (status is "completed" or "succeeded" or "success")
        {
            var remaining = NativeVideoMedia.InlineLimit;
            List<VideoOperationVideoData> videos = [];
            using var delivery = CreateClient(Assets);
            foreach (var (value, type) in assets)
            {
                var mime = type ?? "video/mp4";
                string? encoded;
                if (IsWebUrl(value)) (encoded, mime) = await PublicMediaDelivery.DownloadAsync(delivery, value, mime, remaining, ct);
                else encoded = InlineData(value, "video", ref mime);
                if (encoded is null || !Base64.IsValid(encoded, out var size) || size == 0) continue;
                if ((remaining -= size) < 0) throw new ProviderRequestException("Video output exceeds the gateway's inline size limit.", 413);
                videos.Add(new() { Type = "base64", Data = encoded, MediaType = mime });
            }
            result = videos.Count > 0 ? new VideoOperationCompletedResult { Videos = videos }
                : new VideoOperationErrorResult { Error = "RewindAI video job completed without usable video output." };
        }
        else result = new VideoOperationPendingResult();
        result.ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(raw, key, assets.Select(asset => asset.Value)));
        result.Response = new() { Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        return result;
    }

    private static IEnumerable<(string Value, string? Mime)> VideoAssets(JsonElement element, string? mime = null)
    {
        if (element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } value)
        {
            if (IsWebUrl(value) || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || Base64.IsValid(value))
                yield return (value, mime);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
                foreach (var asset in VideoAssets(child, mime)) yield return asset;
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            var type = Text(element, "mime_type", "media_type", "content_type");
            if (type?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true) mime = type;
            foreach (var name in VideoFields)
                foreach (var asset in VideoAssets(Property(element, name), mime)) yield return asset;
        }
    }
}
