using System.Buffers.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class AimlProvider
{
    private const int VideoLimit = 50 * 1024 * 1024;
    private sealed record VideoOperation(string Id, string Model);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ReadScoped(Id, request.ProviderOptions, new HashSet<string>(["model", "generation_id"], StringComparer.OrdinalIgnoreCase));
        Set(payload, "model", request.Model);
        if (!string.IsNullOrWhiteSpace(request.Prompt)) Set(payload, "prompt", request.Prompt);
        WhenSet(payload, "resolution", request.Resolution);
        WhenSet(payload, "aspect_ratio", request.AspectRatio);
        WhenSet(payload, "duration", request.Duration);
        WhenSet(payload, "seed", request.Seed);
        WhenSet(payload, "generate_audio", request.GenerateAudio);
        if (request.Image is not null) Set(payload, "image_url", MediaUrl(request.Image, "image/png"));
        foreach (var frame in request.FrameImages ?? [])
        {
            if (frame.FrameType is "first_frame" or "first") Set(payload, "image_url", MediaUrl(frame.Image, "image/png"));
            else if (frame.FrameType is "last_frame" or "last") Set(payload, "last_image_url", MediaUrl(frame.Image, "image/png"));
        }
        var images = new List<string>();
        var audio = new List<string>();
        var videos = new List<string>();
        foreach (var reference in request.InputReferences ?? [])
        {
            if (reference.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true) videos.Add(MediaUrl(reference, "video/mp4"));
            else if (reference.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true) audio.Add(MediaUrl(reference, "audio/mpeg"));
            else images.Add(MediaUrl(reference, "image/png"));
        }
        if (images.Count > 0) Set(payload, "reference_image_urls", images);
        if (audio.Count > 0) Set(payload, "audio_urls", audio);
        if (videos.Count > 0 && request.Model == "klingai/video-o1") Set(payload, "video_url", videos[0]);
        else if (videos.Count > 0) Set(payload, "video_urls", videos);

        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(Unsupported("fps"));
        if (request.N is not null and not 1) warnings.Add(Unsupported("n"));
        if (videos.Count > 1 && request.Model == "klingai/video-o1") warnings.Add(Unsupported("multiple video references"));
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "v2/video/generations", payload, Bearer(key), headers, Json, ct);
        var id = String(raw, "id") ?? String(raw, "generation_id");
        if (string.IsNullOrWhiteSpace(id)) throw new JsonException("AIML did not return a generation ID.");
        return new()
        {
            Operation = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoOperation(id, request.Model), Json)), Warnings = warnings,
            ProviderMetadata = MediaMetadata(SafeBody(raw, key, VideoUrls(Property(raw, "video")))),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(pair => pair.Value is not null)
                    .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        VideoOperation job;
        try
        {
            job = JsonSerializer.Deserialize<VideoOperation>(Base64Url.DecodeFromChars(operation), Json) ?? throw new JsonException();
            if (string.IsNullOrWhiteSpace(job.Id) || string.IsNullOrWhiteSpace(job.Model)) throw new JsonException();
        }
        catch (Exception error) when (error is FormatException or JsonException) { throw new ProviderRequestException("Invalid AIML video operation."); }
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, $"v2/video/generations?generation_id={Uri.EscapeDataString(job.Id)}", null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var urls = VideoUrls(Property(raw, "video")).Distinct(StringComparer.Ordinal).ToArray();
        var safe = SafeBody(raw, key, urls);
        var metadata = MediaMetadata(safe);
        var info = new HeaderResponseData { ModelId = job.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var status = String(raw, "status")?.Trim().ToLowerInvariant();
        if (status is "failed" or "error" or "cancelled" or "canceled")
            return new VideoOperationErrorResult { Error = ProviderErrorText.Sanitize(String(Property(safe, "error"), "message")
                ?? String(safe, "message") ?? $"AIML video generation {status}.", [key]) ?? "AIML video generation failed.",
                ProviderMetadata = metadata, Response = info };
        if (status is not ("completed" or "succeeded" or "success"))
            return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = info };
        if (urls.Length == 0)
            return new VideoOperationErrorResult { Error = "AIML video completed without a video URL.", ProviderMetadata = metadata, Response = info };

        var videos = new List<VideoOperationVideoData>();
        foreach (var url in urls)
        {
            string data, mime;
            if (url.StartsWith("data:video/", StringComparison.OrdinalIgnoreCase))
            {
                var delimiter = url.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
                if (delimiter < 0) throw new JsonException("AIML returned an invalid inline video.");
                data = url[(delimiter + 8)..];
                if (data.Length > (long)VideoLimit * 4 / 3 + 4) throw new ProviderRequestException("AIML video exceeds the inline size limit.", 413);
                if (!System.Buffers.Text.Base64.IsValid(data)) throw new JsonException("AIML returned invalid video base64.");
                mime = url[5..delimiter];
            }
            else
            {
                var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
                (data, mime) = await DownloadAsync(url, uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4", VideoLimit, ct);
            }
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = metadata, Response = info };
    }

    private static IEnumerable<string> VideoUrls(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } url) yield return url;
        else if (String(value, "url") is { Length: > 0 } childUrl) yield return childUrl;
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                foreach (var nested in VideoUrls(item)) yield return nested;
    }

    private static string MediaUrl(VideoFile file, string fallback)
    {
        if (file is VideoFileUrl { Url: { Length: > 0 } url }) return url;
        if (string.IsNullOrWhiteSpace(file.Data)) throw new ProviderRequestException("AIML requires media data or a URL.");
        if (file.Data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || file.Data.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || file.Data.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return file.Data;
        return $"data:{file.MediaType ?? fallback};base64,{file.Data}";
    }
}
