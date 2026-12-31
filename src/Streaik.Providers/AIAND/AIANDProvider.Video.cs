using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers;

internal sealed partial class AIANDProvider
{
    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls);
        if (request.Duration is { } seconds) Default(body, "seconds", seconds);
        if (request.AspectRatio is { } ratio) Default(body, "aspect_ratio", ratio);
        if (request.N > 1 || !body.ContainsKey("seconds") || !body.ContainsKey("aspect_ratio"))
            throw new ProviderRequestException("ai& requires one video, seconds and aspect_ratio.", 422);
        var frames = new Dictionary<string, VideoFile>();
        if (request.Image is { } image) frames.Add("first_frame", image);
        foreach (var frame in request.FrameImages ?? [])
            if (frame.FrameType is not ("first_frame" or "last_frame") || !frames.TryAdd(frame.FrameType, frame.Image))
                throw new ProviderRequestException("Expected unique first_frame and last_frame roles.");
        var references = (request.InputReferences ?? []).ToArray();
        if ((frames.Count > 0 || body.ContainsKey("image_reference")) && (references.Length > 0 || body.ContainsKey("references")))
            throw new ProviderRequestException("Frame and reference inputs are mutually exclusive.");
        if (frames.Count > 0 && !body.ContainsKey("image_reference"))
        {
            var pins = new List<object>();
            foreach (var (role, file) in frames) pins.Add(new { role, file_id = await Upload(file, "image") });
            Default(body, "image_reference", pins);
        }
        if (references.Length > 0 && !body.ContainsKey("references"))
        {
            var groups = new Dictionary<string, List<object>>();
            foreach (var file in references)
            {
                var family = Family(file);
                var field = family switch { "image" => "images", "video" => "videos", "audio" => "audio", _ => throw new ProviderRequestException("Invalid reference type.") };
                if (!groups.TryGetValue(field, out var items)) groups[field] = items = [];
                items.Add(new { file_id = await Upload(file, family!) });
            }
            Default(body, "references", groups);
        }
        return await AuthenticatedVideoJobs.StartAsync(client, Id, key, "videos", request, body, headers, ct);

        async Task<string> Upload(VideoFile file, string family)
        {
            var data = Input(file, family, true);
            var split = data.IndexOf(";base64,", StringComparison.Ordinal);
            if (!data.StartsWith("data:", StringComparison.Ordinal) || split < 6) throw new ProviderRequestException("Provide inline references or native file IDs.");
            var mime = data[5..split];
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(family == "image" ? "vision" : family), "purpose");
            try { AddFile(form, "file", new MemoryStream(Convert.FromBase64String(data[(split + 8)..])), mime, "input." + mime.Split('/').Last()); }
            catch (FormatException) { throw new ProviderRequestException("Invalid base64 video reference."); }
            var uploaded = await JsonAsync<JsonElement>(client, HttpMethod.Post, "files", form, "Bearer", key, headers, ct);
            return String(uploaded, "id") ?? throw new JsonException("Missing uploaded file ID.");
        }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await AuthenticatedVideoJobs.PollAsync(client, Id, ApiKey(), operation, $"videos/{operation}", $"videos/{operation}/content", "completed", headers, ct);
    }
}
