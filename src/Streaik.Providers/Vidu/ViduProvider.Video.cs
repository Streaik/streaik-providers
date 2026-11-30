using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ViduProvider
{
    private static readonly HashSet<string> VideoReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "n", "fps", "image", "images", "videos", "frameImages", "inputReferences", "generateAudio" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var frames = request.FrameImages?.ToArray() ?? [];
        var references = request.InputReferences?.ToArray() ?? [];
        if (string.IsNullOrWhiteSpace(request.Prompt) && request.Image is null && frames.Length == 0 && references.Length == 0)
            throw new ProviderRequestException("Vidu requires a prompt or visual input.");
        var warnings = new List<object>();
        if (request.N is > 1) warnings.Add(Unsupported("n"));
        if (request.Fps is not null) warnings.Add(Unsupported("fps"));
        var body = Payload(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoReserved));
        body["model"] = request.Model;
        if (!string.IsNullOrWhiteSpace(request.Prompt)) Set(body, "prompt", request.Prompt);
        if (request.Seed is { } seed) Set(body, "seed", seed);
        if (request.Duration is { } duration) Set(body, "duration", duration);
        if (!string.IsNullOrWhiteSpace(request.Resolution)) Set(body, "resolution", request.Resolution);
        if (request.GenerateAudio is { } audio) Set(body, "audio", audio);

        string endpoint;
        if (frames.Length > 0)
        {
            var first = frames.Where(frame => string.Equals(frame?.FrameType, "first_frame", StringComparison.OrdinalIgnoreCase)).ToArray();
            var last = frames.Where(frame => string.Equals(frame?.FrameType, "last_frame", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (frames.Length != 2 || first.Length != 1 || last.Length != 1)
                throw new ProviderRequestException("Vidu start/end video requires one first_frame and one last_frame.", 422);
            body["images"] = new JsonArray(VideoInput(first[0].Image, "image"), VideoInput(last[0].Image, "image"));
            endpoint = "start-end2video";
        }
        else if (references.Length > 0)
        {
            var images = new JsonArray();
            var videos = new JsonArray();
            foreach (var file in references)
            {
                switch (ReferenceFamily(file))
                {
                    case "image": images.Add(VideoInput(file, "image")); break;
                    case "video": videos.Add(VideoInput(file, "video")); break;
                    default: throw new ProviderRequestException("Vidu references require an image or video media type or a recognizable URL suffix.", 422);
                }
            }
            if (images.Count > 0) body["images"] = images;
            if (videos.Count > 0) body["videos"] = videos;
            endpoint = "reference2video";
        }
        else if (request.Image is { } image)
        {
            body["images"] = new JsonArray(JsonValue.Create(VideoInput(image, "image")));
            endpoint = "img2video";
        }
        else endpoint = "text2video";

        if (!string.IsNullOrWhiteSpace(request.AspectRatio))
        {
            if (endpoint is "text2video" or "reference2video") Set(body, "aspect_ratio", request.AspectRatio);
            else warnings.Add(Unsupported("aspect_ratio"));
        }
        var started = await SendJsonAsync(HttpMethod.Post, endpoint, body, headers, ct);
        return new() { Operation = TaskId(String(started, "task_id")), Warnings = warnings,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, started), Response = ResponseInfo(request.Model) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var raw = await CheckTaskAsync(operation, headers, ct);
        var response = ResponseInfo(String(raw, "model") ?? Id);
        var metadata = NativeMediaOptions.Metadata(Id, raw);
        var state = State(raw);
        if (state is "failed" or "cancelled" or "canceled")
            return new VideoOperationErrorResult { Error = "Vidu video generation failed.", Response = response, ProviderMetadata = metadata };
        if (state != "success") return new VideoOperationPendingResult { Response = response, ProviderMetadata = metadata };
        var videos = new List<VideoOperationVideoData>();
        var remaining = InlineLimit;
        foreach (var url in CreationUrls(raw))
        {
            var (data, mime) = await DownloadAsync(url, "video/mp4", remaining, ct);
            remaining -= data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return videos.Count == 0
            ? new VideoOperationErrorResult { Error = "Vidu returned no video.", Response = response, ProviderMetadata = metadata }
            : new VideoOperationCompletedResult { Videos = videos, Response = response, ProviderMetadata = metadata };
    }

    private static string VideoInput(VideoFile? file, string family)
    {
        if (file is VideoFileUrl url) return InputReference(url.Url, family);
        if (file?.Data is not { Length: > 0 } value) throw new ProviderRequestException("Missing Vidu video input.");
        return InputReference(value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            Uri.TryCreate(value, UriKind.Absolute, out _) ? value : $"data:{file.MediaType};base64,{value}", family);
    }

    private static string? ReferenceFamily(VideoFile? file)
    {
        if (file?.MediaType is { Length: > 0 } mime) return mime.Split('/')[0].ToLowerInvariant();
        // URL-form video files do not carry a MIME type in the public contract. Never fetch input to discover it.
        if (file is not VideoFileUrl reference || !Uri.TryCreate(reference.Url, UriKind.Absolute, out var uri)) return null;
        return Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" => "image",
            ".mp4" or ".webm" or ".mov" or ".m4v" => "video",
            _ => null
        };
    }
}
