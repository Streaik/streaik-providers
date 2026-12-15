using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.BlackForestLabs;

internal sealed partial class BlackForestLabsProvider
{
    private sealed record VideoOperation(string Model, string PollingUrl, decimal? SubmitCost = null);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = request.Model.Trim().ToLowerInvariant();
        if (!VideoModels.Contains(model)) throw new ProviderRequestException("Unsupported Black Forest Labs video model.");
        var flux31 = model == Flux31Video;
        var (endpoint, payload, warnings) = flux31 ? Flux31VideoPayload(request) : VideoPayload(request, model);
        using var client = clients.CreateClient(Id);
        var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, endpoint, payload, Auth(), headers, Json, ct);
        var (_, target) = PollTarget(body, requirePollingUrl: flux31);
        return new()
        {
            // The gateway wraps this value in a protected, model-scoped reference.
            Operation = JsonSerializer.Serialize(new VideoOperation(model, target.AbsoluteUri, flux31 ? Cost(body) : null), Json),
            Warnings = warnings,
            ProviderMetadata = Metadata(body),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow,
                Headers = responseHeaders.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        VideoOperation reference;
        try { reference = JsonSerializer.Deserialize<VideoOperation>(operation, Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new ProviderRequestException("Invalid Black Forest Labs video operation."); }
        if (!VideoModels.Contains(reference.Model) || string.IsNullOrEmpty(reference.PollingUrl))
            throw new ProviderRequestException("Invalid Black Forest Labs video operation.");
        using var client = clients.CreateClient(Id);
        var (status, body) = await PollAsync(client, PollUri(reference.PollingUrl), Auth(), ct);
        var response = new HeaderResponseData { ModelId = reference.Model, Timestamp = DateTime.UtcNow };
        var terminal = Ready(status) || Failed(status);
        var cost = terminal ? Cost(body) ?? (Ready(status) ? reference.SubmitCost : null) : null;
        var metadata = Metadata(WithoutMedia(body, ["sample"]), cost);
        if (Failed(status)) return new VideoOperationErrorResult { Error = $"Black Forest Labs video task failed: {status}.", Response = response, ProviderMetadata = metadata };
        if (!terminal) return new VideoOperationPendingResult { Response = response, ProviderMetadata = metadata };

        var sample = String(Property(body, "result"), "sample");
        if (string.IsNullOrWhiteSpace(sample))
            return new VideoOperationErrorResult { Error = "Black Forest Labs did not return a video.", Response = response, ProviderMetadata = metadata };
        var (data, mime) = !sample.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(sample, UriKind.Absolute, out var url)
            ? await DownloadAsync(url, Path.GetExtension(url.AbsolutePath).ToLowerInvariant() switch
                { ".webm" => "video/webm", ".mov" => "video/quicktime", _ => "video/mp4" }, VideoLimit, ct)
            : Inline(sample, "video/mp4", VideoLimit);
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", MediaType = mime, Data = data }], Response = response, ProviderMetadata = metadata };
    }

    private static (string Endpoint, Dictionary<string, object?> Payload, List<object> Warnings) Flux31VideoPayload(VideoRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("'prompt' is required.");
        var payload = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["prompt"] = request.Prompt };
        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(Warning("fps"));
        if (request.N is > 1) warnings.Add(Warning("n"));
        if (request.Seed is not null) warnings.Add(Warning("seed"));
        if (request.GenerateAudio is not null) warnings.Add(Warning("generate_audio"));

        if (request.ProviderOptions?.TryGetValue(Id, out var options) == true && options.ValueKind != JsonValueKind.Null)
        {
            if (options.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Black Forest Labs provider options must be an object.");
            foreach (var property in options.EnumerateObject())
                if (property.Name.ToLowerInvariant() is not ("model" or "prompt" or "stream" or "n" or "image" or "inputreferences" or "frameimages"))
                    payload[property.Name] = property.Value;
        }
        if (HasNativeValue(payload, "webhook_url"))
            throw new ProviderRequestException("This FLUX 3.1 route polls for results and does not support webhook delivery.");

        // Native settings take precedence over compatibility defaults (including an explicit 'auto').
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) payload.TryAdd("aspect_ratio", request.AspectRatio);
        if (!payload.ContainsKey("duration") && request.Duration is { } duration)
        {
            if (duration is < 5 or > 20 || duration != Math.Truncate(duration))
                throw new ProviderRequestException("FLUX 3.1 Video duration must be a whole number from 5 to 20 seconds.");
            payload["duration"] = (int)duration;
        }
        if (!payload.ContainsKey("resolution") && !string.IsNullOrWhiteSpace(request.Resolution))
            payload["resolution"] = request.Resolution.Trim().ToLowerInvariant() switch
            {
                "hd" or "1280x720" or "720p" => "hd",
                "fhd" or "1920x1080" or "1080p" => "fhd",
                "qhd" or "2560x1440" or "1440p" => "qhd",
                "uhd" or "3840x2160" or "2160p" or "4k" => "uhd",
                _ => throw new ProviderRequestException("FLUX 3.1 Video resolution must be hd, fhd, qhd, or uhd.")
            };

        var startFrame = request.Image;
        if (request.FrameImages?.ToArray() is { Length: > 0 } frames)
        {
            if (startFrame is not null || frames is not [{ Image: { } image, FrameType: { } frameType }]
                || frameType.ToLowerInvariant() is not ("first" or "first_frame" or "firstframe"))
                throw new ProviderRequestException("FLUX 3.1 Video supports only one first frame and no other keyframes.");
            startFrame = image;
        }

        var references = request.InputReferences?.ToArray() ?? [];
        var nativeFrame = HasNativeValue(payload, "start_frame");
        var nativeReferences = HasNativeValue(payload, "references");
        if ((nativeFrame || startFrame is not null) && (nativeReferences || references.Length > 0))
            throw new ProviderRequestException("FLUX 3.1 Video cannot combine a start frame with references.");
        if (nativeFrame && startFrame is not null || nativeReferences && references.Length > 0)
            throw new ProviderRequestException("Supply FLUX 3.1 Video media either in provider options or in the standard fields, not both.");
        if (references.Length > 8 || nativeReferences && payload["references"] is JsonElement raw
            && (raw.ValueKind != JsonValueKind.Array || raw.GetArrayLength() is < 1 or > 8))
            throw new ProviderRequestException("FLUX 3.1 Video requires 1 to 8 references in reference mode.");
        if (startFrame is not null) payload["start_frame"] = VideoInput(Flux31MediaFile(startFrame));
        if (references.Length > 0) payload["references"] = references.Select(Flux31Reference).ToArray();
        return ($"v1/{Flux31Video}", payload, warnings);
    }

    private static VideoFile Flux31MediaFile(VideoFile? file) => file is null || file.Type is "file_id" or "fileId"
        ? throw new ProviderRequestException("FLUX 3.1 Video needs an inline media file or HTTP(S) URL, not a file ID.") : file;

    private static Dictionary<string, string> Flux31Reference(VideoFile file)
    {
        file = Flux31MediaFile(file);
        var value = (file is VideoFileUrl url ? url.Url : file.Data)?.Trim() ?? "";
        var data = Reference(value);
        var isDataUri = value.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
        var sourceUrl = !isDataUri && Uri.TryCreate(data, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;
        var mime = isDataUri ? value[5..value.IndexOf(';')] : file.MediaType;
        var type = mime?.Split('/')[0].ToLowerInvariant();
        if (type is null && sourceUrl is not null)
            type = Path.GetExtension(sourceUrl.AbsolutePath).ToLowerInvariant() switch
            {
                ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".avif" => "image",
                ".mp4" or ".mov" or ".webm" or ".m4v" => "video",
                ".mp3" or ".wav" or ".m4a" or ".aac" or ".flac" or ".ogg" => "audio",
                _ => null
            };
        if (type is not ("image" or "video" or "audio") || file is VideoFileUrl && sourceUrl is null && !isDataUri)
            throw new ProviderRequestException("FLUX 3.1 Video references must be images, videos, or audio. For URLs without a recognized extension, use native 'references' to specify the type.");
        var input = new Dictionary<string, string> { ["type"] = type };
        if (sourceUrl is not null) input["url"] = data;
        else input["base64"] = isDataUri ? value : type == "audio" ? $"data:{mime};base64,{data}" : data;
        return input;
    }

    private static (string Endpoint, Dictionary<string, object?> Payload, List<object> Warnings) VideoPayload(VideoRequest request, string model)
    {
        var tool = model.StartsWith("flux-tools/", StringComparison.Ordinal);
        var draft = model == "flux-3-video-draft-enhance";
        var references = request.InputReferences?.ToArray() ?? [];
        var frames = request.FrameImages?.ToArray() ?? [];
        var imageInput = request.Image is not null || frames.Length > 0;
        var mode = draft ? "draft_enhance" : references.Length > 0 ? "v2v" : imageInput ? "i2v" : "t2v";
        var payload = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(Warning("fps"));
        if (request.N is > 1) warnings.Add(Warning("n"));
        if (request.Seed is not null) warnings.Add(Warning("seed"));
        if (references.Length > 1) warnings.Add(Warning("inputReferences", "Only the first video reference is used."));
        if (draft || tool)
        {
            if (request.AspectRatio is not null) warnings.Add(Warning("aspect_ratio"));
            if (request.Duration is not null) warnings.Add(Warning("duration"));
            if (request.GenerateAudio is not null) warnings.Add(Warning("generate_audio"));
            if (imageInput) warnings.Add(Warning("image inputs"));
        }
        if (request.ProviderOptions?.TryGetValue(Id, out var options) == true && options.ValueKind != JsonValueKind.Null)
        {
            if (options.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Black Forest Labs provider options must be an object.");
            foreach (var property in options.EnumerateObject())
                if (property.Name.ToLowerInvariant() is not ("model" or "mode" or "prompt" or "stream" or "n" or "image" or "inputreferences" or "frameimages"))
                    payload[property.Name] = property.Value;
        }

        if (tool)
        {
            if (request.Resolution is not null) warnings.Add(Warning("resolution"));
            var edit = model == "flux-tools/video-edit-v1";
            var key = edit ? "video" : "input_video";
            if (references.FirstOrDefault() is { } source) Set(key, VideoInput(source));
            if (!HasNativeValue(payload, key)) throw new ProviderRequestException($"'{key}' is required for this FLUX tool.");
            if (edit && (string.IsNullOrWhiteSpace(request.Prompt) || request.Prompt.Length > 4096))
                throw new ProviderRequestException("Video editing requires a prompt of 1 to 4096 characters.");
            if (!string.IsNullOrWhiteSpace(request.Prompt)) Set("prompt", request.Prompt);
            return ($"v1/{model}", payload, warnings);
        }

        Set("mode", mode);
        if (!string.IsNullOrWhiteSpace(request.Resolution)) Set("resolution", request.Resolution);
        if (draft)
        {
            if (!string.IsNullOrWhiteSpace(request.Prompt)) warnings.Add(Warning("prompt"));
            if (references.FirstOrDefault() is { } source) Set("draft_cache", VideoInput(source));
            if (!HasNativeValue(payload, "draft_cache")) throw new ProviderRequestException("Draft enhance requires a draft cache.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("'prompt' is required.");
            Set("prompt", request.Prompt);
            if (!string.IsNullOrWhiteSpace(request.AspectRatio)) Set("aspect_ratio", request.AspectRatio);
            if (request.Duration is { } duration) Set("duration", duration);
            if (request.GenerateAudio is { } audio) Set("generate_audio", audio);
            if (mode == "v2v") Set("start_video", VideoInput(references[0]));
            else if (mode == "i2v") Set("keyframes", Keyframes(request.Image, frames));
        }
        return ("v1/flux-3-video", payload, warnings);

        void Set(string key, object value) { payload.Remove(key); payload[key] = value; }
    }

    private static bool HasNativeValue(Dictionary<string, object?> payload, string key) => payload.GetValueOrDefault(key) switch
    {
        string text => !string.IsNullOrWhiteSpace(text),
        JsonElement { ValueKind: JsonValueKind.String } element => !string.IsNullOrWhiteSpace(element.GetString()),
        JsonElement { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } => true,
        _ => false
    };

    private static string[] Keyframes(VideoFile? first, VideoFrameImage[] frames)
    {
        if (frames.Length > 10) throw new ProviderRequestException("FLUX 3 video supports at most 10 keyframes.");
        VideoFile? last = null;
        var ordered = new List<VideoFile>();
        foreach (var frame in frames)
        {
            var image = frame?.Image ?? throw new ProviderRequestException("Every keyframe must include an image.");
            switch (frame!.FrameType?.ToLowerInvariant())
            {
                case "first" or "first_frame" or "firstframe": first = image; break;
                case "last" or "last_frame" or "lastframe": last = image; break;
                default: ordered.Add(image); break;
            }
        }
        if (first is not null) ordered.Insert(0, first);
        if (last is not null) ordered.Add(last);
        if (ordered.Count is < 1 or > 10) throw new ProviderRequestException("FLUX 3 video requires between 1 and 10 keyframes.");
        return ordered.Select(VideoInput).ToArray();
    }

    private static string VideoInput(VideoFile input) => Reference(input is VideoFileUrl url ? url.Url : input.Data);
}
