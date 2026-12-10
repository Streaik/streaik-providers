using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class MiniMaxProvider : IVideoProvider
{
    private const string H3Model = "MiniMax-H3";
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase) { "model", "stream" };
    private static readonly HashSet<string> H3Ratios = new(StringComparer.OrdinalIgnoreCase)
        { "adaptive", "16:9", "9:16", "4:3", "3:4", "1:1", "21:9" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var h3 = IsH3(request.Model);
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        var payload = ToObject(fields);
        payload["model"] = h3 ? H3Model : request.Model;
        var (first, last) = VideoFrames(request, h3);
        if (h3) ConfigureH3(payload, request, first, last);
        else
        {
            if (!string.IsNullOrWhiteSpace(request.Prompt)) payload["prompt"] = request.Prompt;
            if (first is not null) payload["first_frame_image"] = VideoMedia(first, h3: false);
            if (last is not null) payload["last_frame_image"] = VideoMedia(last, h3: false);
            if (payload["prompt"] is null && payload["first_frame_image"] is null && payload["last_frame_image"] is null)
                throw new ProviderRequestException("MiniMax video requires a prompt or frame image.");
            if (request.Duration is { } duration) payload["duration"] = duration;
            if (!string.IsNullOrWhiteSpace(request.Resolution)) payload["resolution"] = request.Resolution;
        }

        var warnings = new List<object>();
        if (request.Fps is not null) Warn("fps");
        if (request.N is > 1) Warn("n");
        if (request.Seed is not null) Warn("seed");
        if (request.GenerateAudio is not null) Warn("generateAudio");
        if (!h3 && request.InputReferences?.Any() == true) Warn("input_references");
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, h3 ? "v2/video_generation" : "v1/video_generation", payload, Bearer(key), headers, Json, ct);
        EnsureSuccess(raw, key);
        var id = NativeId(raw, "task_id");
        if (!ValidTask(id)) throw new JsonException("MiniMax returned no valid video task ID.");
        return new() { Operation = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id!, request.Model), Json)),
            Warnings = warnings, ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key)),
            Response = VideoInfo(request.Model, NativeHttp.SafeResponseMetadataHeaders(upstream)) };

        void Warn(string feature) => warnings.Add(new { type = "unsupported", feature });
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = DecodeJob(operation);
        var h3 = IsH3(job.Model);
        var taskId = Uri.EscapeDataString(job.TaskId);
        using var client = CreateClient();
        var key = ApiKey();
        using var upstream = await SendAsync(client, HttpMethod.Get, h3 ? $"v2/query/video_generation/{taskId}" : $"v1/query/video_generation?task_id={taskId}",
            null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        EnsureSuccess(raw, key);
        var task = h3 ? Property(raw, "task") : raw;
        if (task.ValueKind != JsonValueKind.Object) throw new JsonException("MiniMax returned no video task details.");
        var response = new HeaderResponseData { Timestamp = DateTime.UtcNow, ModelId = job.Model, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        var status = String(task, "status")?.ToLowerInvariant();
        var url = h3 ? String(Property(task, "content"), "url") : null;
        var metadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key, url));
        if (status is "fail" or "failed" or "cancelled" or "canceled")
            return Failure(ProviderErrorText.Sanitize(String(Property(task, "error"), "message"), [key]) ?? "MiniMax video generation failed.");
        if (status is "queued" or "running" or "preparing" or "processing" or "queueing" or "pending")
            return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (status != (h3 ? "succeeded" : "success")) return Failure("MiniMax returned an unknown video status.");

        if (!h3)
        {
            var fileId = NativeId(task, "file_id");
            if (string.IsNullOrWhiteSpace(fileId)) return Failure("MiniMax completed the video without a file ID.");
            var file = await JsonAsync<JsonElement>(client, HttpMethod.Get, $"v1/files/retrieve?file_id={Uri.EscapeDataString(fileId)}", null,
                "Bearer", key, headers, ct);
            EnsureSuccess(file, key);
            url = String(Property(file, "file"), "download_url");
            var safe = ToObject(NativeMediaOptions.SafeResult(raw, key, url));
            safe["file_retrieval"] = Copy(NativeMediaOptions.SafeResult(file, key, url));
            metadata[Id] = JsonSerializer.SerializeToElement(safe, Json);
        }
        if (string.IsNullOrWhiteSpace(url)) return Failure("MiniMax completed the video without a download URL.");
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
        var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch { ".mov" => "video/quicktime", ".webm" => "video/webm", _ => "video/mp4" };
        using var assets = CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, fallback, VideoLimit, ct);
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
            ProviderMetadata = metadata, Response = response, Warnings = [] };

        VideoOperationErrorResult Failure(string reason) => new() { Error = reason, ProviderMetadata = metadata, Response = response };
    }

    private static void ConfigureH3(JsonObject payload, VideoRequest request, VideoFile? first, VideoFile? last)
    {
        var prompt = request.Prompt?.Trim();
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 7000)
            throw new ProviderRequestException("MiniMax-H3 requires a prompt of 1 to 7000 characters.");
        var references = request.InputReferences?.ToArray() ?? [];
        if ((first is not null || last is not null) && references.Length > 0)
            throw new ProviderRequestException("MiniMax-H3 frame images and reference inputs are mutually exclusive.");
        if (last is not null && first is null) throw new ProviderRequestException("MiniMax-H3 requires a first frame when using a last frame.");
        var content = new JsonArray(ToObject(new { type = "text", text = prompt }));
        if (first is not null) content.Add(Reference(first, "image", "first_frame"));
        if (last is not null) content.Add(Reference(last, "image", "last_frame"));
        foreach (var reference in references)
        {
            var kind = reference.MediaType?.Split('/')[0].ToLowerInvariant();
            if (kind is not ("image" or "audio" or "video")) throw new ProviderRequestException("MiniMax-H3 references must be images, audio, or video.");
            content.Add(Reference(reference, kind, "reference_" + kind));
        }
        var duration = request.Duration ?? 5;
        var resolution = (request.Resolution ?? "768P").Trim().ToUpperInvariant();
        var ratio = first is not null ? "adaptive" : request.AspectRatio?.Trim() ?? (references.Length > 0 ? "adaptive" : "16:9");
        if (duration is < 4 or > 15) throw new ProviderRequestException("MiniMax-H3 video duration must be between 4 and 15 seconds.");
        if (resolution is not ("768P" or "2K")) throw new ProviderRequestException("MiniMax-H3 resolution must be 768P or 2K.");
        if (!H3Ratios.Contains(ratio) || first is null && references.Length == 0 && ratio.Equals("adaptive", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Invalid MiniMax-H3 aspect ratio.");
        payload["content"] = content;
        payload["duration"] = duration;
        payload["resolution"] = resolution;
        payload["ratio"] = ratio.ToLowerInvariant();

        static JsonObject Reference(VideoFile file, string kind, string role)
        {
            var field = kind + "_url";
            return new() { ["type"] = field, [field] = new JsonObject { ["url"] = VideoMedia(file, h3: true) }, ["role"] = role };
        }
    }

    private static (VideoFile? First, VideoFile? Last) VideoFrames(VideoRequest request, bool h3)
    {
        var first = h3 ? request.Image : null;
        VideoFile? last = null;
        foreach (var frame in request.FrameImages ?? [])
        {
            if (frame?.Image is not { } image) throw new ProviderRequestException("MiniMax video frames require an image.");
            switch (frame.FrameType?.ToLowerInvariant())
            {
                case "first" or "first_frame" or "firstframe" when first is null: first = image; break;
                case "last" or "last_frame" or "lastframe" when last is null: last = image; break;
                default: throw new ProviderRequestException("MiniMax accepts at most one first frame and one last frame.");
            }
        }
        return (first ?? request.Image, last);
    }

    private static string VideoMedia(VideoFile file, bool h3)
    {
        var data = file.GetDataOrUrl()?.Trim();
        if (string.IsNullOrWhiteSpace(data)) throw new ProviderRequestException("MiniMax video reference media is empty.");
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || h3 && data.StartsWith("mm_file://", StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(data, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") return data;
        if (string.IsNullOrWhiteSpace(file.MediaType) || !Base64.IsValid(data)) throw new ProviderRequestException("MiniMax video references require a URL or base64 data and a media type.");
        return $"data:{file.MediaType};base64,{data}";
    }

    private static VideoJob DecodeJob(string operation)
    {
        if (operation.Length is > 0 and <= 2048)
            try
            {
                var job = JsonSerializer.Deserialize<VideoJob>(Base64Url.DecodeFromChars(operation), Json);
                if (job is not null && ValidTask(job.TaskId) && !string.IsNullOrWhiteSpace(job.Model)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid MiniMax video operation.");
    }

    private static bool IsH3(string model) => model.Equals(H3Model, StringComparison.OrdinalIgnoreCase);
    private static bool ValidTask(string? id) => id is { Length: > 0 and <= 256 } && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
    private static string? NativeId(JsonElement raw, string name) => Property(raw, name) is { ValueKind: JsonValueKind.Number } value ? value.GetRawText() : String(raw, name);
    private static HeaderResponseData VideoInfo(string model, Dictionary<string, string?> headers) => new() { Timestamp = DateTime.UtcNow, ModelId = model,
        Headers = headers.Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!) };

    private sealed record VideoJob(string TaskId, string Model);
}
