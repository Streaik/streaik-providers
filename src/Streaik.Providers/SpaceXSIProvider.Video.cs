using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers;

internal sealed partial class SpaceXSIProvider : IVideoProvider
{
    private const string VideoPath = "v1/videos/";
    private const string BaseVideoModel = "grok-imagine-video";
    internal const string ExtensionModel = BaseVideoModel + "/extension";
    internal const string VideoAssets = Id + "-video-assets";

    internal static bool IsVideoModel(string model) => model.Equals(BaseVideoModel, StringComparison.OrdinalIgnoreCase)
        || model.StartsWith(BaseVideoModel + "-", StringComparison.OrdinalIgnoreCase)
        || model.Equals(ExtensionModel, StringComparison.OrdinalIgnoreCase);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls);
        var references = (request.InputReferences ?? []).ToArray();
        var videos = references.Where(file => Family(file) == "video").ToArray();
        var frames = (request.FrameImages ?? []).ToArray();
        var extension = request.Model.Equals(ExtensionModel, StringComparison.OrdinalIgnoreCase);
        var nativeVideo = body.TryGetValue("video", out var source) && source.ValueKind != JsonValueKind.Null;
        var edit = !extension && (nativeVideo || videos.Length > 0);
        var warnings = new List<object>();
        NativeMediaOptions.Set(body, "model", extension ? BaseVideoModel : request.Model);
        if (!string.IsNullOrWhiteSpace(request.Prompt)) Default(body, "prompt", request.Prompt);
        Warn(request.N is > 1, "n");
        Warn(request.Fps.HasValue, "fps");
        Warn(request.Seed.HasValue, "seed");
        Warn(request.GenerateAudio.HasValue, "generateAudio");

        string endpoint;
        if (edit || extension)
        {
            if (videos.Length > 1 || (nativeVideo && videos.Length != 0))
                throw new ProviderRequestException("Provide exactly one source video, as an attachment or native video input.", 422);
            if (nativeVideo && source.ValueKind != JsonValueKind.Object)
                throw new ProviderRequestException("SpaceXSI video must be an object with a URL or file ID.", 422);
            if (!nativeVideo)
            {
                if (videos.Length != 1) throw new ProviderRequestException("SpaceXSI video extension requires a source video.", 422);
                body["video"] = JsonSerializer.SerializeToElement(new { url = Input(videos[0], "video", allowInline: true) }, Json);
            }
            if (references.Length != videos.Length || request.Image is not null || frames.Length > 0)
                throw new ProviderRequestException("SpaceXSI video editing and extension accept a single video attachment and no other attachments.", 422);
            Warn(request.AspectRatio is not null, "aspectRatio");
            Warn(request.Resolution is not null, "resolution");
            Warn(edit && request.Duration.HasValue, "duration");
            endpoint = extension ? "extensions" : "edits";
        }
        else
        {
            if (request.AspectRatio is { } ratio) Default(body, "aspect_ratio", ratio);
            if (request.Resolution is { } resolution) Default(body, "resolution", resolution);
            AddGenerationInputs(body, request.Image, frames, references);
            endpoint = "generations";
        }
        if (!edit && request.Duration is { } duration && !body.ContainsKey("seconds")) Default(body, "duration", duration);
        if (string.IsNullOrWhiteSpace(StringFromBody("prompt")) && (edit || extension || !HasValue("image")
            || HasValue("reference_images") || HasValue("reference_audios")))
            throw new ProviderRequestException("SpaceXSI requires a prompt except for image-to-video generation.", 422);

        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, VideoPath + endpoint, body, Bearer(key), headers, Json, ct);
        var id = String(raw, "request_id");
        if (!ValidId(id)) throw new JsonException("SpaceXSI did not return a valid video request ID.");
        return new() { Operation = id!, Warnings = warnings,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key)),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(pair => pair.Key, pair => pair.Value!) } };

        void Warn(bool unsupported, string feature) { if (unsupported) warnings.Add(new { type = "unsupported", feature }); }
        bool HasValue(string field) => body.TryGetValue(field, out var value) && value.ValueKind != JsonValueKind.Null;
        string? StringFromBody(string field) => body.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static void AddGenerationInputs(Dictionary<string, JsonElement> body, VideoFile? image, VideoFrameImage[] frames, VideoFile[] references)
    {
        var seen = new HashSet<string>();
        foreach (var frame in frames)
        {
            var field = frame?.FrameType switch { "first_frame" => "image", "last_frame" => "last_frame", _ => null };
            if (field is null || !seen.Add(field)) throw new ProviderRequestException("Provide at most one first frame and one last frame.", 422);
            if (!body.ContainsKey(field)) Default(body, field, new { url = Input(frame!.Image, "image", allowInline: true) });
        }
        if (image is not null && !body.ContainsKey("image")) Default(body, "image", new { url = Input(image, "image", allowInline: true) });
        var images = new List<object>();
        var audio = new List<object>();
        foreach (var file in references)
        {
            switch (Family(file))
            {
                case "image":
                    if (!body.ContainsKey("reference_images")) images.Add(new { url = Input(file, "image", allowInline: true) });
                    break;
                case "audio":
                    if (!body.ContainsKey("reference_audios")) audio.Add(new { url = Input(file, "audio", allowInline: true) });
                    break;
                default:
                    throw new ProviderRequestException("Use a typed SpaceXSI image, audio, or video attachment, or specify the native input directly.", 422);
            }
        }
        if (images.Count > 0) Default(body, "reference_images", images);
        if (audio.Count > 0) Default(body, "reference_audios", audio);
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidId(operation)) throw new ProviderRequestException("Invalid SpaceXSI video request ID.");
        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Get, VideoPath + Uri.EscapeDataString(operation), null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var video = Property(raw, "video");
        var file = Property(video, "file_output");
        var url = String(video, "url");
        var publicUrl = String(file, "public_url");
        var moderated = Property(video, "respect_moderation").ValueKind == JsonValueKind.False;
        var state = String(raw, "status");
        VideoOperationStatusResult result;
        switch (state)
        {
            case "pending": result = new VideoOperationPendingResult(); break;
            case "failed": result = Error(Failure(raw, key, "SpaceXSI video generation failed.")); break;
            case "done" when moderated:
                result = Error("SpaceXSI withheld the video due to moderation."); break;
            case "done" when (string.IsNullOrWhiteSpace(url) ? publicUrl : url) is { Length: > 0 } asset && !string.IsNullOrWhiteSpace(asset):
                using (var delivery = CreateClient(VideoAssets)) result = await DownloadAsync(delivery, asset, null, ct);
                break;
            case "done" when String(file, "file_id") is { } fileId && ValidId(fileId):
                result = await GetStoredVideoAsync(client, fileId, key, headers, ct); break;
            case "done": result = Error("SpaceXSI completed without a playable video URL. Check the provider's storage or upload result."); break;
            default: throw new JsonException("Unexpected SpaceXSI video status.");
        }
        var metadata = NativeMediaOptions.SafeMediaResult(raw, key, [url ?? "", publicUrl ?? ""]);
        if (moderated)
        {
            var safe = ToObject(metadata);
            if (safe["video"] is JsonObject withheld)
            {
                withheld.Remove("url");
                withheld.Remove("file_output");
            }
            metadata = JsonSerializer.SerializeToElement(safe, Json);
        }
        result.ProviderMetadata = NativeMediaOptions.Metadata(Id, metadata);
        result.Response = new() { ModelId = String(raw, "model") ?? "", Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        return result;
    }

    private static async Task<VideoOperationCompletedResult> GetStoredVideoAsync(HttpClient client, string id, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        // The authenticated Files API is on the fixed provider origin; never send the key to an asset URL.
        using var content = await SendAsync(client, HttpMethod.Get, $"v1/files/{Uri.EscapeDataString(id)}/content", null, "Bearer", key, headers, ct);
        var mime = content.Content.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream") mime = "video/mp4";
        if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new IOException("SpaceXSI Files returned non-video content.");
        if (content.Content.Headers.ContentLength > InlineLimit) throw new ProviderRequestException("Media exceeds the gateway's inline size limit.", 413);
        await using var stream = await content.Content.ReadAsStreamAsync(ct);
        return Completed(await BoundedBase64Async(stream, InlineLimit, ct), mime);
    }

    private static VideoOperationErrorResult Error(string message) => new() { Error = message };
}
