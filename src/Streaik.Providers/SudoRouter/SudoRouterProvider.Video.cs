using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class SudoRouterProvider
{
    private const string VideoPath = "video/generations", OperationPrefix = "srv1_";
    private static readonly HashSet<string> VideoControls = new(NativeVideoMedia.Controls, StringComparer.OrdinalIgnoreCase)
    { "prompt", "task_id", "operation" };

    private sealed record VideoJob(string TaskId, string Model);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("SudoRouter requires a video prompt.");
        var body = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(body, "model", request.Model);
        Set(body, "prompt", request.Prompt);
        if (request.AspectRatio is { Length: > 0 } ratio) Set(body, "aspect_ratio", ratio);
        if (request.Duration is { } duration) Set(body, "duration", Convert.ToString(duration, CultureInfo.InvariantCulture));
        if (request.Resolution is { Length: > 0 } resolution) Set(body, "resolution", resolution);
        if (request.Image is { } image) Set(body, "image", StripDataUrl(NativeVideoMedia.Input(image, "image", allowInline: true)));

        var warnings = new List<object>();
        if (request.Seed is not null) warnings.Add(new { type = "unsupported", feature = "seed" });
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.InputReferences?.Any() == true || request.FrameImages?.Any() == true)
            warnings.Add(new { type = "unsupported", feature = "inputReferences/frameImages" });

        var key = ApiKey();
        var (raw, response) = await VideoRequestAsync(HttpMethod.Post, VideoPath, JsonContent.Create(body, options: Json), request.Model, key, headers, ct);
        if (Failed(VideoStatus(raw))) throw new ProviderRequestException(NativeVideoMedia.Failure(raw, key, "SudoRouter could not start the video."), 502);
        if (String(raw, "task_id") is not { } id || !NativeVideoMedia.ValidId(id)) throw new JsonException("SudoRouter returned an invalid video task ID.");
        var job = new VideoJob(id, request.Model);
        return new() { Operation = OperationPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(job, Json)), Warnings = warnings,
            ProviderMetadata = Metadata(Id, SafeMediaResult(raw, key, VideoUrls(raw))), Response = response };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ParseVideoOperation(operation);
        var key = ApiKey();
        var (raw, response) = await VideoRequestAsync(HttpMethod.Get, $"{VideoPath}/{job.TaskId}", null, job.Model, key, headers, ct);
        var status = VideoStatus(raw);
        var urls = VideoUrls(raw).Distinct(StringComparer.Ordinal).ToArray();
        var meta = Metadata(Id, SafeMediaResult(raw, key, urls));
        if (Failed(status)) return new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(Property(raw, "data"), key,
            NativeVideoMedia.Failure(raw, key, $"SudoRouter video generation failed ({status}).")), Response = response, ProviderMetadata = meta };
        if (status is not ("SUCCESS" or "COMPLETED")) return new VideoOperationPendingResult { Response = response, ProviderMetadata = meta };
        if (urls.Length == 0) return new VideoOperationErrorResult { Error = "SudoRouter completed without a video URL.", Response = response, ProviderMetadata = meta };

        using var delivery = CreateClient(Assets);
        var remaining = NativeVideoMedia.InlineLimit;
        var videos = new List<VideoOperationVideoData>();
        foreach (var url in urls)
        {
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            if (key.Length >= 8 && Uri.UnescapeDataString(url).Contains(key, StringComparison.Ordinal))
                throw new JsonException("SudoRouter returned a video asset URL containing the API credential.");
            var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
            { ".webm" => "video/webm", ".mov" => "video/quicktime", _ => "video/mp4" };
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, remaining, ct);
            if (!Base64.IsValid(data, out var length) || length <= 0 || !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
                throw new JsonException("SudoRouter returned an invalid video asset.");
            remaining -= length;
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = videos, Response = response, ProviderMetadata = meta };
    }

    private async Task<(JsonElement Raw, HeaderResponseData Response)> VideoRequestAsync(HttpMethod method, string path, HttpContent? body,
        string model, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, method, path, body, "Bearer", key, headers, ct);
        await response.Content.LoadIntoBufferAsync(1024 * 1024, ct);
        return (await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), new HeaderResponseData { ModelId = model, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response).Where(field => !field.Value.Contains(key, StringComparison.Ordinal)).ToDictionary() });
    }

    private static string? VideoStatus(JsonElement root)
        => (String(Property(root, "data"), "status") ?? String(root, "status"))?.ToUpperInvariant();

    private static bool Failed(string? status) => status is "FAILURE" or "FAILED" or "ERROR" or "CANCELED" or "CANCELLED";

    private static IEnumerable<string> VideoUrls(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
            foreach (var field in node.EnumerateObject())
            {
                if (field.Name is "url" or "video_url" && field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() is { Length: > 0 } url)
                    yield return url;
                else foreach (var nested in VideoUrls(field.Value)) yield return nested;
            }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var item in node.EnumerateArray())
                foreach (var url in VideoUrls(item)) yield return url;
    }

    private static VideoJob ParseVideoOperation(string operation)
    {
        if (operation.Length <= 2048 && operation.StartsWith(OperationPrefix, StringComparison.Ordinal))
            try
            {
                if (JsonSerializer.Deserialize<VideoJob>(Base64Url.DecodeFromChars(operation.AsSpan(OperationPrefix.Length)), Json) is { } job
                    && NativeVideoMedia.ValidId(job.TaskId) && job.Model is { Length: > 0 and <= 512 } && !job.Model.Any(char.IsControl)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid SudoRouter video operation.");
    }
}
