using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers;

internal sealed partial class TogetherProvider : IVideoProvider
{
    // The existing named client points at /v1/; video is hosted at the root /v2/ API.
    private const string VideoPath = "/v2/videos";
    internal const string VideoAssets = Id + "-video-assets";
    private static readonly HashSet<string> DocumentedVideoModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "ByteDance/Seedance-1.0-lite", "ByteDance/Seedance-1.0-pro", "ByteDance/Seedance-2.0", "ByteDance/Seedance-2.5",
        "google/veo-3.1", "google/veo-3.1-lite", "minimax/video-01-director", "Wan-AI/wan2.7-i2v", "Wan-AI/wan2.7-r2v",
        "Wan-AI/wan2.7-t2v", "Wan-AI/wan2.7-videoedit"
    };

    internal bool IsVideoModel(string model) => DocumentedVideoModels.Contains(model)
        || ConfiguredApiKey() is { Length: > 0 } key
            && cache.TryGetValue<HashSet<string>>(VideoCatalogCacheKey(key), out var videoModels) && videoModels?.Contains(model) == true;

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls);
        NativeMediaOptions.Set(body, "model", request.Model);
        if (!string.IsNullOrWhiteSpace(request.Prompt)) Default(body, "prompt", request.Prompt);
        if (request.AspectRatio is { } ratio) Default(body, "ratio", ratio);
        if (request.Resolution is { } resolution) Default(body, "resolution", resolution);
        if (request.Duration is { } duration) Default(body, "seconds", duration.ToString(CultureInfo.InvariantCulture));
        if (request.Seed is { } seed) Default(body, "seed", seed);
        if (request.GenerateAudio is { } audio) Default(body, "generate_audio", audio);
        if (request.Fps is { } fps && !body.ContainsKey("fps"))
        {
            if (fps is < 1 or > int.MaxValue || fps != Math.Truncate(fps))
                throw new ProviderRequestException("Together video requires a positive integer frame rate.", 422);
            Default(body, "fps", (int)fps);
        }
        AddMedia(body, request);

        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, VideoPath, body, Bearer(key), headers, Json, ct);
        var id = String(raw, "id");
        if (!ValidId(id)) throw new JsonException("Together did not return a valid video job ID.");
        var url = String(Property(raw, "outputs"), "video_url");
        return new() { Operation = id!, Warnings = request.N is > 1 ? [new { type = "unsupported", feature = "n" }] : [],
            ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(raw, key, [url ?? ""])),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(pair => pair.Key, pair => pair.Value!) } };
    }

    private static void AddMedia(Dictionary<string, JsonElement> body, VideoRequest request)
    {
        var frames = (request.FrameImages ?? []).ToArray();
        var references = (request.InputReferences ?? []).ToArray();
        if (request.Image is null && frames.Length == 0 && references.Length == 0) return;
        var scoped = body.GetValueOrDefault("media");
        if (scoped.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object)) return; // Let Together validate explicit native media.
        var media = scoped.ValueKind == JsonValueKind.Object ? ToObject(scoped) : new JsonObject();
        var startImage = request.Image;
        if (startImage is not null && request.Model.Equals("Wan-AI/wan2.7-r2v", StringComparison.OrdinalIgnoreCase))
        {
            references = [startImage, .. references];
            startImage = null;
        }
        if (!media.ContainsKey("frame_images") && (frames.Length > 0 || startImage is not null))
        {
            var pins = new List<object>();
            var seen = new HashSet<string>();
            foreach (var frame in frames)
            {
                var name = frame?.FrameType switch { "first_frame" => "first", "last_frame" => "last", _ => null };
                if (name is null || !seen.Add(name)) throw new ProviderRequestException("Provide at most one first frame and one last frame.", 422);
                pins.Add(new { input_image = Input(frame!.Image, "image", allowInline: false), frame = name });
            }
            if (startImage is not null && !seen.Contains("first"))
                pins.Insert(0, new { input_image = Input(startImage, "image", allowInline: false), frame = "first" });
            media["frame_images"] = JsonSerializer.SerializeToNode(pins, Json);
        }
        var groups = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        foreach (var file in references)
        {
            var family = Family(file);
            var field = family switch
            {
                "image" => "reference_images",
                "video" when request.Model.Equals("Wan-AI/wan2.7-videoedit", StringComparison.OrdinalIgnoreCase) => "source_video",
                "video" => "reference_videos",
                "audio" => "audio_inputs",
                _ => throw new ProviderRequestException("Use a recognizable Together media URL or set the native media input directly.", 422)
            };
            if (media.ContainsKey(field)) continue;
            if (!groups.TryGetValue(field, out var items)) groups[field] = items = [];
            var url = Input(file, family!, allowInline: false);
            items.Add(field == "reference_videos" ? new { video = url } : url);
        }
        foreach (var (field, items) in groups)
        {
            if (field == "source_video" && items.Count > 1) throw new ProviderRequestException("Together video editing requires a single source video.", 422);
            media[field] = JsonSerializer.SerializeToNode(field == "source_video" ? items[0] : items, Json);
        }
        if (media.Count > 0) body["media"] = JsonSerializer.SerializeToElement(media, Json);
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidId(operation)) throw new ProviderRequestException("Invalid Together video job ID.");
        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Get, $"{VideoPath}/{Uri.EscapeDataString(operation)}", null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var url = String(Property(raw, "outputs"), "video_url");
        VideoOperationStatusResult result;
        switch (String(raw, "status"))
        {
            case "in_progress": result = new VideoOperationPendingResult(); break;
            case "failed": result = new VideoOperationErrorResult { Error = Failure(raw, key, "Together video generation failed.") }; break;
            case "completed" when !string.IsNullOrWhiteSpace(url):
                using (var delivery = CreateClient(VideoAssets)) result = await DownloadAsync(delivery, url, String(raw, "output_format"), ct);
                break;
            case "completed": result = new VideoOperationErrorResult { Error = "Together completed the video job without a playable video URL." }; break;
            default: throw new JsonException("Unexpected Together video status.");
        }
        result.ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(raw, key, [url ?? ""]));
        result.Response = new() { ModelId = String(raw, "model") ?? "", Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        return result;
    }
}
