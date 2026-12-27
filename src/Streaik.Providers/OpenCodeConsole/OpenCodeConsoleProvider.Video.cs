using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers;

internal sealed partial class OpenCodeConsoleProvider : IVideoProvider
{
    private const string MiniMaxVideo = "minimax";
    private const string XaiVideo = "xai/v1";
    private const string RouterVideo = "openrouter/api/v1";
    private const string GeminiVideo = "google/v1beta";

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var entry = await RequireModelAsync(request.Model, "video", ct);
        var family = entry.Endpoints["videos"];
        if (request.N is not (null or 1)) throw new ProviderRequestException("OpenCode video operations accept one job per request.");
        var payload = VideoBody(request, family);
        var path = family switch
        {
            MiniMaxVideo => "minimax/v2/video_generation",
            XaiVideo => "xai/v1/videos/generations",
            RouterVideo => "openrouter/api/v1/videos",
            _ => "google/v1beta/interactions"
        };
        using var client = CreateClient();
        var key = ApiKey();
        using var response = await SendAsync(client, HttpMethod.Post, path, JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var jobId = String(raw, family == MiniMaxVideo ? "task_id" : family == XaiVideo ? "request_id" : "id");
        if (!ValidId(jobId)) throw new JsonException("OpenCode returned no valid video job ID.");
        return new()
        {
            Operation = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(family, jobId!, request.Model), Json)),
            ProviderMetadata = VideoMetadata(raw, key), Response = VideoResponseInfo(request.Model, response)
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ParseJob(operation);
        var path = job.Family switch
        {
            MiniMaxVideo => $"minimax/v2/query/video_generation/{job.Id}",
            XaiVideo => $"xai/v1/videos/{job.Id}",
            RouterVideo => $"openrouter/api/v1/videos/{job.Id}",
            _ => $"google/v1beta/interactions/{job.Id}"
        };
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var task = job.Family == MiniMaxVideo && Property(raw, "task") is { ValueKind: JsonValueKind.Object } nested ? nested : raw;
        var status = String(task, "status");
        VideoOperationStatusResult result;
        if (status is "queued" or "pending" or "running" or "in_progress") result = new VideoOperationPendingResult();
        else if (status is "succeeded" or "done" or "completed" or "requires_action")
        {
            try
            {
                var outputs = await VideoOutputsAsync(job, task, client, key, ct);
                result = outputs.Count > 0 ? new VideoOperationCompletedResult { Videos = outputs }
                    : new VideoOperationErrorResult { Error = "OpenCode completed the job without a usable video." };
            }
            catch (UpstreamHttpException error) when (job.Family == RouterVideo && error.StatusCode == System.Net.HttpStatusCode.NotFound
                && Property(task, "usage").ValueKind != JsonValueKind.Object)
            {
                // OpenRouter can publish completion before the content endpoint has settled the charge.
                result = new VideoOperationPendingResult();
            }
        }
        else if (status is "failed" or "cancelled" or "expired" or "incomplete")
        {
            var message = Array(Property(task, "errors")).Select(error => String(error, "message")).FirstOrDefault();
            result = new VideoOperationErrorResult { Error = Failure(task, key,
                ProviderErrorText.Sanitize(message, [key]) ?? $"OpenCode video job was {status}.") };
        }
        else throw new JsonException("OpenCode returned an unknown video job status.");
        result.ProviderMetadata = VideoMetadata(raw, key, OpenCodeCost(task));
        result.Response = VideoResponseInfo(job.Model, response);
        return result;
    }

    private async Task<List<VideoOperationVideoData>> VideoOutputsAsync(VideoJob job, JsonElement task, HttpClient client, string key, CancellationToken ct)
    {
        if (job.Family == GeminiVideo)
        {
            var remaining = InlineLimit;
            var outputs = new List<VideoOperationVideoData>();
            foreach (var item in Array(Property(task, "steps")).Where(step => String(step, "type") == "model_output")
                .SelectMany(step => Array(Property(step, "content"))))
                if (String(item, "type") == "video" && String(item, "data") is { Length: > 0 } data
                    && String(item, "mime_type") is { } mime && mime.StartsWith("video/", StringComparison.Ordinal))
                {
                    if (!Base64.IsValid(data, out var length) || (remaining -= length) < 0)
                        throw new IOException("OpenCode returned invalid or oversized video data.");
                    outputs.Add(new() { Type = "base64", Data = data, MediaType = mime });
                }
            return outputs;
        }
        if (job.Family == RouterVideo)
        {
            var remaining = InlineLimit;
            var outputs = new List<VideoOperationVideoData>();
            foreach (var value in Array(Property(task, "unsigned_urls")))
            {
                var match = $"{Origin}/inference/openrouter/api/v1/videos/{job.Id}/content?index=";
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } link || !link.StartsWith(match, StringComparison.Ordinal)
                    || link[match.Length..] is not { Length: > 0 and <= 6 } index || index.Any(c => !char.IsAsciiDigit(c)))
                    throw new JsonException("OpenCode returned an invalid video content URL.");
                using var media = await SendAsync(client, HttpMethod.Get, $"openrouter/api/v1/videos/{job.Id}/content?index={index}",
                    null, "Bearer", key, new Dictionary<string, string>(), ct);
                var mime = media.Content.Headers.ContentType?.MediaType ?? "video/mp4";
                if (mime == "application/octet-stream") mime = "video/mp4";
                if (!mime.StartsWith("video/", StringComparison.Ordinal)) throw new IOException("OpenCode did not return video bytes.");
                await using var stream = await media.Content.ReadAsStreamAsync(ct);
                var bytes = await BoundedBytesAsync(stream, remaining, ct);
                remaining -= bytes.Count;
                outputs.Add(new() { Type = "base64", Data = Convert.ToBase64String(bytes.AsSpan()), MediaType = mime });
            }
            return outputs;
        }
        if (String(Property(task, job.Family == XaiVideo ? "video" : "content"), "url") is not { } url) return [];
        using var assets = CreateClient(Assets);
        return [.. (await DownloadAsync(assets, url, null, ct)).Videos];
    }

    private static Dictionary<string, JsonElement> VideoBody(VideoRequest request, string family)
    {
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls);
        NativeMediaOptions.Set(fields, "model", request.Model);
        var references = (request.InputReferences ?? []).ToArray();
        var frames = (request.FrameImages ?? []).ToArray();
        if (frames.Any(frame => frame.FrameType is not ("first_frame" or "last_frame")))
            throw new ProviderRequestException("Unknown OpenCode frame role.");

        if (family == MiniMaxVideo)
        {
            var content = new List<object> { new { type = "text", text = request.Prompt } };
            if (request.Image is { } first) content.Add(MiniMaxReference(first, "image", "first_frame"));
            foreach (var frame in frames) content.Add(MiniMaxReference(frame.Image, "image", frame.FrameType));
            foreach (var file in references)
            {
                var kind = Family(file) ?? throw new ProviderRequestException("Video reference media type is required.");
                content.Add(MiniMaxReference(file, kind, "reference_" + kind));
            }
            Default(fields, "content", content);
            if (request.AspectRatio is not null) Default(fields, "ratio", request.AspectRatio);
        }
        else if (family == GeminiVideo)
        {
            var content = new List<object> { new { type = "text", text = request.Prompt } };
            if (request.Image is { } first) content.Add(GeminiVideoReference(first));
            foreach (var frame in frames) content.Add(GeminiVideoReference(frame.Image));
            foreach (var file in references) content.Add(GeminiVideoReference(file));
            Default(fields, "input", content);
            var format = fields.TryGetValue("response_format", out var native) ? ToObject(native) : new JsonObject();
            format["type"] ??= "video";
            if (request.Duration is { } duration) format["duration"] ??= duration.ToString(System.Globalization.CultureInfo.InvariantCulture) + "s";
            if (request.Resolution is { } resolution) format["resolution"] ??= resolution;
            if (request.AspectRatio is { } ratio) format["aspect_ratio"] ??= ratio;
            NativeMediaOptions.Set(fields, "response_format", format);
            return fields;
        }
        else
        {
            Default(fields, "prompt", request.Prompt);
            if (request.AspectRatio is not null) Default(fields, "aspect_ratio", request.AspectRatio);
            if (family == XaiVideo)
            {
                if (request.Image is { } first) Default(fields, "image", new { url = Input(first, "image", true) });
                foreach (var frame in frames) Default(fields, frame.FrameType == "first_frame" ? "image" : "last_frame", new { url = Input(frame.Image, "image", true) });
                if (references.Length > 0) Default(fields, "reference_images", references.Select(file => new { url = Input(file, "image", true) }).ToArray());
            }
            else
            {
                var images = frames.Select(frame => RouterReference(frame.Image, "image", frame.FrameType)).ToList();
                if (request.Image is { } first) images.Insert(0, RouterReference(first, "image", "first_frame"));
                if (images.Count > 0) Default(fields, "frame_images", images);
                if (references.Length > 0) Default(fields, "input_references", references.Select(file => RouterReference(file,
                    Family(file) ?? throw new ProviderRequestException("Video reference media type is required."), null)).ToArray());
                if (request.Seed is not null) Default(fields, "seed", request.Seed);
            }
        }
        if (request.Duration is { } seconds) Default(fields, "duration", seconds);
        if (request.Resolution is not null) Default(fields, "resolution", request.Resolution);
        if (request.GenerateAudio is not null) Default(fields, "generate_audio", request.GenerateAudio);
        return fields;
    }

    private static object MiniMaxReference(VideoFile file, string kind, string role)
        => new Dictionary<string, object> { ["type"] = kind + "_url", [kind + "_url"] = new { url = Input(file, kind, true) }, ["role"] = role };

    private static object RouterReference(VideoFile file, string kind, string? frame)
    {
        var item = new Dictionary<string, object> { ["type"] = kind + "_url", [kind + "_url"] = new { url = Input(file, kind, kind == "image") } };
        if (frame is not null) item["frame_type"] = frame;
        return item;
    }

    private static object GeminiVideoReference(VideoFile file)
    {
        var kind = Family(file);
        if (kind is not ("image" or "video")) throw new ProviderRequestException("Gemini Omni accepts image and video references.");
        var value = Input(file, kind, true);
        var separator = value.IndexOf(";base64,", StringComparison.Ordinal);
        return separator >= 5 && value.StartsWith("data:", StringComparison.Ordinal)
            ? new { type = kind, mime_type = value[5..separator], data = value[(separator + 8)..] }
            : new { type = kind, mime_type = file.MediaType ?? (kind == "image" ? "image/png" : "video/mp4"), uri = value };
    }

    private static HeaderResponseData VideoResponseInfo(string model, HttpResponseMessage response)
        => new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };

    private static Dictionary<string, JsonElement>? VideoMetadata(JsonElement raw, string key, decimal? cost = null)
    {
        var metadata = ToObject(raw);
        if (metadata["steps"] is JsonArray steps)
            foreach (var step in steps.OfType<JsonObject>())
                if (step["content"] is JsonArray content)
                    foreach (var item in content.OfType<JsonObject>()) if (item["type"]?.GetValue<string>() == "video") item.Remove("data");
        return ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id,
            NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(metadata, Json), key)), cost);
    }

    private static VideoJob ParseJob(string operation)
    {
        if (operation.Length <= 2048)
            try
            {
                if (JsonSerializer.Deserialize<VideoJob>(Base64Url.DecodeFromChars(operation), Json) is { } job && ValidId(job.Id)
                    && job.Family is MiniMaxVideo or XaiVideo or RouterVideo or GeminiVideo && !string.IsNullOrWhiteSpace(job.Model)) return job;
            }
            catch (Exception exception) when (exception is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid OpenCode video operation.");
    }

    private sealed record VideoJob(string Family, string Id, string Model);
}
