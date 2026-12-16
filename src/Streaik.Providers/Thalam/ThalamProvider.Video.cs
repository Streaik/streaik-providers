using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Thalam;

internal sealed partial class ThalamProvider
{
    private const string VideoPrefix = "tlv1_";
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "stream" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        SetDefault("prompt", request.Prompt);
        SetDefault("duration", request.Duration);
        SetDefault("resolution", request.Resolution);
        SetDefault("aspect_ratio", request.AspectRatio);
        SetDefault("generate_audio", request.GenerateAudio);
        if (request.Image is { } image && !payload.ContainsKey("image_url"))
            NativeMediaOptions.Set(payload, "image_url", ImageReference((image as VideoFileUrl)?.Url ?? image.Data
                ?? throw new ProviderRequestException("Thalam requires an image URL or inline image data."), image.MediaType));
        if (string.IsNullOrWhiteSpace(Field(payload, "prompt")) && !payload.ContainsKey("image_url"))
            throw new ProviderRequestException("Thalam requires a video prompt or source image.");
        NativeMediaOptions.Set(payload, "model", request.Model);

        var warnings = new List<object>();
        Warn(request.Seed is not null && !payload.ContainsKey("seed"), "seed");
        Warn(request.Fps is not null && !payload.ContainsKey("fps"), "fps");
        Warn(request.N is > 1, "n");
        Warn(request.InputReferences?.Any() == true, "inputReferences");
        Warn(request.FrameImages?.Any() == true, "frameImages");
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "videos/generations", payload, NativeHttp.Bearer(key), headers, Json, ct);
        var task = TaskId(raw) ?? TaskId(Property(raw, "task"));
        if (!ValidTask(task)) throw new JsonException("Thalam returned no valid video task ID.");
        return new()
        {
            Operation = VideoPrefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(task, request.Model), Json)),
            Warnings = warnings, ProviderMetadata = VideoMetadata(raw, key),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
                .Where(header => header.Value is not null).ToDictionary(header => header.Key, header => header.Value!) }
        };

        void SetDefault<T>(string name, T value)
        {
            if (value is not null && !payload.ContainsKey(name)) NativeMediaOptions.Set(payload, name, value);
        }
        void Warn(bool unsupported, string feature)
        {
            if (unsupported) warnings.Add(new { type = "unsupported", feature });
        }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ParseOperation(operation);
        var key = ApiKey();
        using var client = CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Get, "videos/tasks/" + Uri.EscapeDataString(job.TaskId));
        NativeHttp.Bearer(key)(message.Headers);
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var task = Property(raw, "task");
        if ((TaskId(task) ?? TaskId(raw)) is { } returnedId && returnedId != job.TaskId) throw new JsonException("Thalam returned a different video task.");
        var status = (String(task, "status") ?? String(raw, "status"))?.ToLowerInvariant() ?? throw new JsonException("Thalam returned no video status.");
        var info = new HeaderResponseData { ModelId = job.Model ?? Id, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var metadata = VideoMetadata(raw, key);
        if (status is "task_status_failed" or "task_status_cancelled" or "task_status_canceled" or "failed" or "error" or "cancelled" or "canceled")
        {
            var safe = metadata[Id];
            var safeTask = Property(safe, "task");
            return Error(ProviderErrorText.Sanitize(Failure(safeTask) ?? Failure(safe), [key]) ?? "Thalam video task failed.");
        }
        if (status is not ("task_status_succeed" or "succeeded" or "success" or "completed"))
            return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = info };
        var urls = VideoUrls(raw).Distinct(StringComparer.Ordinal).ToArray();
        if (urls.Length == 0) return Error("Thalam completed the task without a video URL.");
        using var delivery = CreateClient(Assets);
        var videos = new List<VideoOperationVideoData>();
        var remaining = VideoLimit;
        foreach (var url in urls)
        {
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, VideoMime(url), remaining, ct);
            if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || !System.Buffers.Text.Base64.IsValid(data, out var length) || length <= 0)
                return Error("Thalam did not return a usable video asset.");
            remaining -= length;
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = metadata, Response = info };

        VideoOperationErrorResult Error(string error) => new() { Error = error, ProviderMetadata = metadata, Response = info };
    }

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement raw, string key)
        => NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(raw, key, VideoUrls(raw)));
    private static IEnumerable<string> VideoUrls(JsonElement raw)
    {
        var task = Property(raw, "task");
        return Array(Property(raw, "videos")).Concat(Array(Property(task, "videos"))).Append(raw).Append(task)
            .Select(row => String(row, "video_url") ?? String(row, "videoUrl") ?? String(row, "url"))
            .OfType<string>().Where(url => !string.IsNullOrWhiteSpace(url));
    }
    private static string VideoMime(string url) => Path.GetExtension(url.Split('?', '#')[0]).ToLowerInvariant() switch
    { ".webm" => "video/webm", ".mov" => "video/quicktime", _ => "video/mp4" };
    private static string? Failure(JsonElement raw) => String(raw, "reason") ?? String(raw, "message") ?? ProviderErrorText.FromJson(raw);
    private static string? TaskId(JsonElement raw) => String(raw, "task_id") ?? String(raw, "taskId") ?? String(raw, "id");
    private static bool ValidTask([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? id)
        => id is { Length: > 0 and <= 256 } && id is not ("." or "..") && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static VideoJob ParseOperation(string operation)
    {
        if (operation.StartsWith(VideoPrefix, StringComparison.Ordinal) && operation.Length <= 2048)
            try
            {
                var job = JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(operation[VideoPrefix.Length..]), Json);
                if (job is { Model.Length: > 0 and <= 512 } && ValidTask(job.TaskId)) return job;
            }
            catch (Exception ex) when (ex is JsonException or FormatException) { }
        else if (ValidTask(operation)) return new(operation, null);
        throw new ProviderRequestException("Invalid Thalam video operation.");
    }
    private sealed record VideoJob(string TaskId, string? Model);
}
