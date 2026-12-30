using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class VidModelProvider
{
    // The marketplace catalog is broader than the generation OpenAPI.
    internal static bool IsVideoModel(string model) => model is
        "vidgen2.0-i2v" or "vidgen2.0-video-extend" or
        "vidvox2.0-i2v" or "vidvox2.0-turbo-i2v" or "vidvox2.0-r2v" or "vidvox2.0-turbo-r2v" or
        "vidvox2.0-t2v" or "vidvox2.0-turbo-t2v" or "vidvox2.0-video-edit" or "vidvox2.0-turbo-video-edit";

    private static bool IsImageModel(string model) => model is
        "vidgen1.0-facesync-image" or "vidgen1.0-portraitlive-image" or "vidgen1.0-skinreal-image" or
        "vidgen1.0-stylesync-image" or "vidgen1.0-image-edit" or "vidvox1.0-image-edit" or "vidvox1.0-image-edit-pro";

    private sealed record Media(string Type, string Url);
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt" };

    private sealed class Options(IReadOnlyDictionary<string, JsonElement>? properties)
    {
        private readonly Dictionary<string, JsonElement> fields = NativeMediaOptions.Read(Id, properties, Reserved);

        public T? Get<T>(string name)
        {
            if (!fields.TryGetValue(name, out var value)) return default;
            try { return value.Deserialize<T>() ?? throw new ProviderRequestException($"Missing VidModel {name}."); }
            catch (JsonException) { throw new ProviderRequestException($"Invalid VidModel {name}."); }
        }

        // The task API returns a string. Keep its digits intact when replayed by a JavaScript client.
        public long SourceTaskId()
        {
            var value = fields.GetValueOrDefault("sourceTaskId");
            if (value.ValueKind is JsonValueKind.Number or JsonValueKind.String && ValidId(value.ToString())
                && long.TryParse(value.ToString(), out var id)) return id;
            throw new ProviderRequestException("VidGen extension requires an int64 sourceTaskId.");
        }

        public string? Callback()
        {
            var url = Get<string>("callbackUrl");
            if (url != null && (url.Length > 1024 || !url.StartsWith("https://", StringComparison.Ordinal)
                || !Uri.TryCreate(url, UriKind.Absolute, out _)))
                throw new ProviderRequestException("VidModel callbackUrl must be an HTTPS URL of at most 1024 characters.");
            return url;
        }

        public List<Media> Inputs(IEnumerable<Media> sources, params string[] roles)
        {
            var inputs = sources.ToList();
            if (fields.TryGetValue("media", out var media))
            {
                if (media.ValueKind != JsonValueKind.Array || inputs.Count != 0)
                    throw new ProviderRequestException("Supply VidModel media as an array or use URL references, not both.");
                foreach (var item in media.EnumerateArray()) inputs.Add(new(String(item, "type") ?? "", String(item, "url") ?? ""));
            }
            foreach (var input in inputs)
                if (!roles.Contains(input.Type) || !Uri.TryCreate(input.Url, UriKind.Absolute, out var uri)
                    || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.IsLoopback)
                    throw new ProviderRequestException("VidModel requires a supported media role and a public HTTP(S) URL.");
            return inputs;
        }
    }

    private static object ImageBody(string model, string prompt, string? size, int? count,
        IEnumerable<string?> urls, IReadOnlyDictionary<string, JsonElement>? properties)
    {
        if (!IsImageModel(model) || prompt is null) throw new ProviderRequestException("Invalid VidModel image model or prompt.");
        var options = new Options(properties);
        var callbackUrl = options.Callback();
        var edit = model.Contains("-image-edit", StringComparison.Ordinal);
        var role = edit ? "referenceImage" : "faceImage";
        var media = options.Inputs(urls.Select(url => new Media(role, url ?? "")), role);
        if (edit && media.Count == 0) throw new ProviderRequestException("VidModel edits require at least one reference image URL.");
        var resultCount = options.Get<int?>("resultCount") ?? count ?? 1;
        if (model.StartsWith("vidvox", StringComparison.Ordinal))
        {
            var resolution = options.Get<string>("resolution") ?? "1K";
            if (resolution is not ("1K" or "2K") || resultCount is < 1 or > 4)
                throw new ProviderRequestException("VidVox edits require 1K or 2K and 1–4 results.");
            return new { model, prompt, resolution, resultCount, media, callbackUrl };
        }
        if (resultCount is not (1 or 4 or 9)) throw new ProviderRequestException("VidGen requires 1, 4 or 9 results.");
        if (edit) return new { model, prompt, resultCount, media, callbackUrl };
        var style = model == "vidgen1.0-stylesync-image";
        size = (options.Get<string>("size") ?? size)?.Replace('x', ':');
        if (size is null or "auto") size = style ? "896:1152" : "768:1152";
        if (style ? size != "896:1152" : size is not ("768:1152" or "1152:768"))
            throw new ProviderRequestException("Unsupported size for this VidModel image model.");
        return new { model, prompt, size, resultCount, media = media.Count == 0 ? null : media, callbackUrl };
    }

    private static IEnumerable<Media> References(VideoRequest request, bool firstFrame)
    {
        foreach (var frame in request.FrameImages ?? [])
        {
            if (!firstFrame || frame.FrameType != "first_frame" || frame.Image is not VideoFileUrl image)
                throw new ProviderRequestException("VidModel supports only first-frame URLs for image-to-video.");
            yield return new("firstFrame", image.Url);
        }
        foreach (var input in (request.InputReferences ?? []).Prepend(request.Image).OfType<VideoFile>())
        {
            if (input is not VideoFileUrl file) throw new ProviderRequestException("VidModel requires public input URLs, not inline files.");
            var video = file.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true
                || Path.GetExtension(file.Url.Split('?', '#')[0]).ToLowerInvariant() is ".mp4" or ".mov";
            yield return new(video ? "referenceVideo" : firstFrame ? "firstFrame" : "referenceImage", file.Url);
        }
    }

    private static object VideoBody(VideoRequest request)
    {
        var model = request.Model;
        var prompt = request.Prompt;
        if (!IsVideoModel(model) || prompt is null || prompt.EnumerateRunes().Count() > 1500 || request.N is not (null or 1))
            throw new ProviderRequestException("VidModel requires a supported video model, one result and a prompt of at most 1500 characters.");
        var options = new Options(request.ProviderOptions);
        var callbackUrl = options.Callback();
        var firstFrame = model.EndsWith("-i2v", StringComparison.Ordinal);
        var media = options.Inputs(References(request, firstFrame), firstFrame ? ["firstFrame"] : ["referenceImage", "referenceVideo"]);
        var videos = media.Count(item => item.Type == "referenceVideo");
        var resolution = options.Get<string>("resolution") ?? request.Resolution ?? "720p";
        var vidGen = model.StartsWith("vidgen", StringComparison.Ordinal);
        if (!vidGen && resolution is not ("720p" or "1080p")) throw new ProviderRequestException("VidVox requires 720p or 1080p.");
        if (model.EndsWith("-video-edit", StringComparison.Ordinal))
        {
            if (prompt.Length == 0 || videos != 1 || media.Count > 11)
                throw new ProviderRequestException("VidVox video edits require a prompt, one video and up to ten images.");
            return new { model, prompt, resolution, media, callbackUrl };
        }
        var duration = options.Get<int?>("duration") ?? request.Duration ?? 5;
        if (duration is not (5 or 10 or 15 or 20 or 25 or 30) || (vidGen || videos > 0) && duration > 15)
            throw new ProviderRequestException("Invalid VidModel duration for the selected model and media.");
        if (firstFrame && (media.Count == 0 || !vidGen && media.Count != 1))
            throw new ProviderRequestException("VidModel requires a first-frame image; VidVox accepts exactly one.");
        if (vidGen)
        {
            var outputAudio = options.Get<bool?>("outputAudio") ?? request.GenerateAudio ?? false;
            if (firstFrame) return new { model, prompt, duration, outputAudio, media, callbackUrl };
            if (media.Count != 0) throw new ProviderRequestException("VidGen extension takes a sourceTaskId instead of media.");
            var sourceTaskId = options.SourceTaskId();
            var partialAudio = options.Get<bool?>("partialAudio") ?? false;
            return new { model, prompt, sourceTaskId, duration, outputAudio, partialAudio, callbackUrl };
        }
        var ratio = options.Get<string>("ratio") ?? request.AspectRatio ?? "adaptive";
        if (ratio is not ("adaptive" or "21:9" or "16:9" or "9:16" or "1:1" or "3:4" or "4:3"))
            throw new ProviderRequestException("Unsupported VidVox aspect ratio.");
        if (model.EndsWith("-t2v", StringComparison.Ordinal))
        {
            if (media.Count != 0) throw new ProviderRequestException("VidVox text-to-video cannot take media.");
            return new { model, prompt, resolution, duration, ratio, callbackUrl };
        }
        if (media.Count == 0 || videos > 3 || media.Count - videos > 10)
            throw new ProviderRequestException("VidVox requires references with at most ten images and three videos.");
        return new { model, prompt, resolution, duration, ratio, media, callbackUrl };
    }
}
