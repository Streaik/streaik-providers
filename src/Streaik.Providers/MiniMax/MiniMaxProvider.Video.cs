using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class MiniMaxProvider : IVideoProvider
{
    private const string H3Model = "MiniMax-H3";
    private static readonly Dictionary<string, string[]> H3Resolutions = new(StringComparer.OrdinalIgnoreCase)
    {
        [H3Model] = ["480P", "768P", "2K"],
        ["MiniMax-H3-Highspeed"] = ["480P", "768P"],
        ["MiniMax-H3-Lite"] = ["480P", "768P"],
        ["MiniMax-H3-Max"] = ["480P", "768P", "1080P"],
        ["MiniMax-H3-Max-Turbo"] = ["480P", "768P", "1080P"],
        ["MiniMax-H3-MG"] = ["768P", "2K"],
        ["MiniMax-H3-NC"] = ["480P", "768P"]
    };
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase) { "model", "stream" };
    private static readonly HashSet<string> H3Ratios = new(StringComparer.OrdinalIgnoreCase)
        { "adaptive", "16:9", "9:16", "4:3", "3:4", "1:1", "21:9" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!H3Resolutions.TryGetValue(request.Model, out var resolutions))
            throw new ProviderRequestException("Unsupported MiniMax video model.");
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        var payload = ToObject(fields);
        var model = H3Resolutions.Keys.First(id => id.Equals(request.Model, StringComparison.OrdinalIgnoreCase));
        payload["model"] = model;
        var (first, last) = VideoFrames(request);
        var references = ConfigureH3(payload, request, model, resolutions, first, last);
        if (request.GenerateAudio is { } audio) payload["generate_audio"] = audio;

        var warnings = new List<object>();
        if (request.Fps is not null) Warn("fps");
        if (request.N is > 1) Warn("n");
        if (request.Seed is not null) Warn("seed");
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "v2/video_generation", payload, Bearer(key), headers, Json, ct);
        EnsureSuccess(raw, key);
        var id = NativeId(raw, "task_id");
        if (!ValidTask(id)) throw new JsonException("MiniMax returned no valid video task ID.");
        return new() { Operation = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id!, model, references), Json)),
            Warnings = warnings, ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key)),
            Response = VideoInfo(request.Model, NativeHttp.SafeResponseMetadataHeaders(upstream)) };

        void Warn(string feature) => warnings.Add(new { type = "unsupported", feature });
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = DecodeJob(operation);
        var taskId = Uri.EscapeDataString(job.TaskId);
        using var client = CreateClient();
        var key = ApiKey();
        using var upstream = await SendAsync(client, HttpMethod.Get, $"v2/query/video_generation/{taskId}",
            null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        EnsureSuccess(raw, key);
        var task = Property(raw, "task") is { ValueKind: JsonValueKind.Object } nested ? nested : raw;
        if (task.ValueKind != JsonValueKind.Object) throw new JsonException("MiniMax returned no video task details.");
        var response = new HeaderResponseData { Timestamp = DateTime.UtcNow, ModelId = job.Model, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        var status = String(task, "status")?.ToLowerInvariant();
        var url = String(Property(task, "content"), "url");
        var metadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key, url));
        if (status is "fail" or "failed" or "cancelled" or "canceled")
            return Failure(ProviderErrorText.Sanitize(String(Property(task, "error"), "message"), [key]) ?? "MiniMax video generation failed.");
        if (status is "queued" or "running" or "preparing" or "processing" or "queueing" or "pending")
            return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (status != "succeeded") return Failure("MiniMax returned an unknown video status.");
        if (string.IsNullOrWhiteSpace(url)) return Failure("MiniMax completed the video without a download URL.");
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
        var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch { ".mov" => "video/quicktime", ".webm" => "video/webm", _ => "video/mp4" };
        using var assets = CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, fallback, VideoLimit, ct);
        if (H3VideoCost(job.Model, task, job.References) is { } cost)
            metadata["gateway"] = JsonSerializer.SerializeToElement(new { cost }, Json);
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
            ProviderMetadata = metadata, Response = response, Warnings = [] };

        VideoOperationErrorResult Failure(string reason) => new() { Error = reason, ProviderMetadata = metadata, Response = response };
    }

    private static bool ConfigureH3(JsonObject payload, VideoRequest request, string model, string[] resolutions, VideoFile? first, VideoFile? last)
    {
        var prompt = request.Prompt?.Trim();
        var references = request.InputReferences?.ToArray() ?? [];
        var hasFrames = first is not null || last is not null;
        if (hasFrames && references.Length > 0)
            throw new ProviderRequestException("MiniMax-H3 frame images and reference inputs are mutually exclusive.");
        var content = new JsonArray();
        if (!string.IsNullOrWhiteSpace(prompt)) content.Add(ToObject(new { type = "text", text = prompt }));
        if (first is not null) content.Add(Reference(first, "image", "first_frame"));
        if (last is not null) content.Add(Reference(last, "image", "last_frame"));
        foreach (var reference in references)
        {
            var kind = reference.MediaType?.Split('/')[0].ToLowerInvariant();
            if (kind is not ("image" or "audio" or "video")) throw new ProviderRequestException("MiniMax-H3 references must be images, audio, or video.");
            content.Add(Reference(reference, kind, "reference_" + kind));
        }
        if (content.Count == 0 && payload["content"] is not JsonArray)
            throw new ProviderRequestException("MiniMax-H3 requires a video prompt.");
        if (content.Count > 0)
        {
            var maxPrompt = model == "MiniMax-H3-Max" ? 50_000 : 7_000;
            if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > maxPrompt)
                throw new ProviderRequestException($"MiniMax-H3 requires a prompt of 1 to {maxPrompt} characters.");
            payload["content"] = content;
        }
        else
        {
            content = (JsonArray)payload["content"]!;
            hasFrames = content.Any(item => Role(item) is "first_frame" or "last_frame");
        }
        var referenceMode = content.Any(item => Role(item) is "reference_image" or "reference_video" or "reference_audio");
        var constrainedRatio = model is "MiniMax-H3-Lite" or "MiniMax-H3-NC";
        var minDuration = model is "MiniMax-H3-Max" or "MiniMax-H3-Max-Turbo" ? 5 : 4;
        if (request.Duration is { } duration)
        {
            if (duration < minDuration || duration > 15) throw new ProviderRequestException($"{model} video duration must be between {minDuration} and 15 seconds.");
            payload["duration"] = duration;
        }
        payload["duration"] ??= 5;
        if (request.Resolution is { } requested)
        {
            var resolution = requested.Trim().ToUpperInvariant();
            if (!resolutions.Contains(resolution)) throw new ProviderRequestException($"Unsupported {model} resolution.");
            payload["resolution"] = resolution;
        }
        payload["resolution"] ??= "768P";
        if (request.AspectRatio is { } ratio)
        {
            if (!H3Ratios.Contains(ratio.Trim())) throw new ProviderRequestException("Invalid MiniMax-H3 aspect ratio.");
            payload["ratio"] = ratio.Trim().ToLowerInvariant();
        }
        payload["ratio"] ??= hasFrames || referenceMode && !constrainedRatio ? "adaptive" : "16:9";
        return referenceMode;

        static JsonObject Reference(VideoFile file, string kind, string role)
        {
            var field = kind + "_url";
            return new() { ["type"] = field, [field] = new JsonObject { ["url"] = VideoMedia(file) }, ["role"] = role };
        }

        static string? Role(JsonNode? item) => item is JsonObject entry && entry["role"] is JsonValue value
            && value.TryGetValue<string>(out var role) ? role : null;
    }

    private static (VideoFile? First, VideoFile? Last) VideoFrames(VideoRequest request)
    {
        var first = request.Image;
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

    private static string VideoMedia(VideoFile file)
    {
        var data = file.GetDataOrUrl()?.Trim();
        if (string.IsNullOrWhiteSpace(data)) throw new ProviderRequestException("MiniMax video reference media is empty.");
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || data.StartsWith("mm_file://", StringComparison.OrdinalIgnoreCase)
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
                if (job is not null && ValidTask(job.TaskId) && !string.IsNullOrWhiteSpace(job.Model) && H3Resolutions.ContainsKey(job.Model)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid MiniMax video operation.");
    }

    private static decimal? H3VideoCost(string model, JsonElement task, bool? references)
    {
        // The native task meter reports the actual output resolution and the chargeable media counts.
        var usage = Property(task, "usage");
        var input = Count(usage, "input_seconds");
        var output = Count(usage, "output_seconds");
        var images = Count(usage, "input_image_count");
        if (input is null || output is null || images is null) return null;
        var rates = (model, String(task, "resolution"), references) switch
        {
            (H3Model, "2K", _) => (.13m, .13m, .04m, 5),
            (H3Model, "768P", _) => (.08m, .08m, .04m, 5),
            (H3Model, "480P", _) => (.038m, .038m, .04m, 5),
            ("MiniMax-H3-Highspeed", "768P", _) => (.06m, .06m, .03m, 5),
            ("MiniMax-H3-Highspeed", "480P", _) => (.04m, .04m, .03m, 5),
            ("MiniMax-H3-Lite", "768P", _) => (.04m, .04m, .02m, 5),
            ("MiniMax-H3-Lite", "480P", _) => (.025m, .025m, .02m, 5),
            ("MiniMax-H3-Max", "1080P", _) => (.16m, .143m, .074m, 2),
            ("MiniMax-H3-Max", "768P", _) => (.08m, .143m, .074m, 2),
            ("MiniMax-H3-Max", "480P", _) => (.05m, .0553m, .074m, 2),
            ("MiniMax-H3-Max-Turbo", "1080P", not null) => (.08m, .12m, .06m, 2),
            ("MiniMax-H3-Max-Turbo", "768P", true) => (.08m, .12m, .06m, 2),
            ("MiniMax-H3-Max-Turbo", "768P", false) => (.04m, 0m, .06m, 2),
            ("MiniMax-H3-Max-Turbo", "480P", true) => (.05m, .04m, .06m, 2),
            ("MiniMax-H3-Max-Turbo", "480P", false) => (.025m, 0m, .06m, 2),
            ("MiniMax-H3-MG", "2K", true) => (.12m, .12m, 0m, 0),
            ("MiniMax-H3-MG", "2K", false) => (.10m, 0m, 0m, 0),
            ("MiniMax-H3-MG", "768P", true) => (.06m, .06m, 0m, 0),
            ("MiniMax-H3-MG", "768P", false) => (.04m, 0m, 0m, 0),
            ("MiniMax-H3-NC", "768P", _) => (.03m, .03m, .015m, 5),
            ("MiniMax-H3-NC", "480P", _) => (.022m, .022m, .011m, 5),
            _ => default
        };
        return rates.Item1 > 0 ? output * rates.Item1 + input * rates.Item2 + Math.Max(0, images.Value - rates.Item4) * rates.Item3 : null;

        static int? Count(JsonElement body, string name) => Property(body, name) is { ValueKind: JsonValueKind.Number } value
            && value.TryGetInt32(out var count) && count >= 0 ? count : null;
    }
    private static bool ValidTask(string? id) => id is { Length: > 0 and <= 256 } && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
    private static string? NativeId(JsonElement raw, string name) => Property(raw, name) is { ValueKind: JsonValueKind.Number } value ? value.GetRawText() : String(raw, name);
    private static HeaderResponseData VideoInfo(string model, Dictionary<string, string?> headers) => new() { Timestamp = DateTime.UtcNow, ModelId = model,
        Headers = headers.Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!) };

    private sealed record VideoJob(string TaskId, string Model, bool? References = null);
}
