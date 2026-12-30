using System.Net.Http.Json;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers;

internal sealed partial class VoizumProvider
{
    private const string Clip = "ai-video", Avatar = "avatar-video";
    internal static bool IsVideoModel(string model) => model is Clip or Avatar;
    private static string PathFor(string model) => model switch
    {
        Clip => "v1/clips", Avatar => "v3/videos", _ => throw new ProviderRequestException("Invalid Voizum video model.")
    };

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement job)
    {
        var details = ToObject(job);
        details.Remove("video_url");
        if (UsageCounts(job, "credits", "credits_charged", "seconds", "duration") is { } usage) details["usage"] = Copy(usage);
        return Metadata(Id, details);
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.N is not (null or 1) || request.Seed.HasValue || request.Fps.HasValue || request.GenerateAudio == false)
            throw new ProviderRequestException("Voizum generates one video with sound and no seed or FPS control.", 422);
        var path = PathFor(request.Model);
        var key = RequiredKey(credentials, Id);
        using var content = request.Model == Clip ? ClipBody(request) : AvatarBody(request);
        var job = await SendJobAsync(path, key, ct, content, headers);
        var jobId = JobId(job, request.Model == Clip ? "clip_id" : "id");
        return new() { Operation = $"{request.Model}/{jobId}", ProviderMetadata = VideoMetadata(job),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = request.Model, Headers = new Dictionary<string, string>() } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (operation.Split('/') is not [var model, var jobId] || !ValidId(jobId)) throw new ProviderRequestException("Invalid Voizum operation.");
        var path = $"{PathFor(model)}/{jobId}";
        var key = RequiredKey(credentials, Id);
        var job = await SendJobAsync(path, key, ct);
        if (JobId(job, model == Clip ? "clip_id" : "id") != jobId) throw new JsonException("Mismatched Voizum video ID.");
        var status = String(job, "status");
        VideoOperationStatusResult result;
        if (status == "processing" || status == (model == Clip ? "queued" : "pending")) result = new VideoOperationPendingResult();
        else if (status is "canceled" or "failed" or "error" || Property(job, "expired").ValueKind == JsonValueKind.True)
            result = new VideoOperationErrorResult { Error = String(job, "failure_message") ?? Failure(job, key, "Voizum video failed, expired or was canceled.") };
        else if (status == (model == Clip ? "done" : "completed"))
        {
            var mime = model == Avatar && String(job, "background") == "transparent" ? "video/webm" : "video/mp4";
            var file = await DownloadAsync(path + "/video", key, mime, ct);
            result = Completed(Convert.ToBase64String(file.Data.AsSpan()), file.Mime);
        }
        else throw new JsonException("Invalid Voizum video status.");
        result.ProviderMetadata = VideoMetadata(job);
        result.Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Headers = new Dictionary<string, string>() };
        return result;
    }

    private static void RequireHttps(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0)
            throw new ProviderRequestException("Voizum requires a public HTTPS media URL.");
    }

    private static HttpContent ClipBody(VideoRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt) || request.Prompt.Length > 2000) throw new ProviderRequestException("Expected a 1–2000 character clip prompt.");
        var fields = MediaJobs.Options(Id, request.ProviderOptions, "format", "quality", "seconds", "previous_clip_id", "image_url", "webhook_url");
        Set(fields, "prompt", request.Prompt);
        Default(fields, "format", request.AspectRatio ?? "16:9");
        Default(fields, "seconds", request.Duration ?? 5);
        if (request.Resolution is { } resolution)
            Default(fields, "quality", resolution switch { "1080p" or "1920x1080" or "1080x1920" => "hd", "720p" or "1280x720" or "720x1280" => "fast",
                _ => throw new ProviderRequestException("Expected 720p or 1080p.") });
        if (fields["seconds"].ValueKind != JsonValueKind.Number || !fields["seconds"].TryGetInt32(out var seconds) || seconds is < 4 or > 20
            || StringOption(fields, "format") is not ("16:9" or "9:16" or "1:1") || StringOption(fields, "quality") is not (null or "fast" or "hd"))
            throw new ProviderRequestException("Expected a 4–20 second fast or HD clip in 16:9, 9:16 or 1:1.");
        var images = new List<VideoFile>();
        if (request.Image != null) images.Add(request.Image);
        images.AddRange(request.InputReferences ?? []);
        foreach (var frame in request.FrameImages ?? [])
        {
            if (frame.FrameType != "first_frame") throw new ProviderRequestException("Voizum supports only a first frame.", 422);
            images.Add(frame.Image);
        }
        if (images.Count + (fields.ContainsKey("image_url") ? 1 : 0) + (fields.ContainsKey("previous_clip_id") ? 1 : 0) > 1)
            throw new ProviderRequestException("Supply a single first frame or a previous clip, not both.");
        if (images.Count == 1)
        {
            var image = Input(images[0], "image", allowInline: true);
            if (image.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = image.IndexOf(',');
                if (comma < 0 || image[..comma] is not ("data:image/png;base64" or "data:image/jpeg;base64" or "data:image/webp;base64")
                    || !System.Buffers.Text.Base64.IsValid(image.AsSpan(comma + 1), out var length) || length == 0 || length > 10 * 1024 * 1024)
                    throw new ProviderRequestException("Expected a JPG, PNG or WebP up to 10 MB.");
                var form = new MultipartFormDataContent();
                AddFields(form, ToObject(fields));
                AddDataImage(form, "image", image);
                return form;
            }
            Set(fields, "image_url", image);
        }
        if (fields.ContainsKey("image_url")) RequireHttps(StringOption(fields, "image_url"));
        return JsonContent.Create(fields);
    }

    private static HttpContent AvatarBody(VideoRequest request)
    {
        if (request.Image != null || request.FrameImages?.Any() == true || request.Duration.HasValue)
            throw new ProviderRequestException("Voizum uses an existing avatar and the duration of its script or audio.", 422);
        var fields = MediaJobs.Options(Id, request.ProviderOptions, "avatar_id", "scene", "script", "voice_id", "voice_settings", "audio_url", "audio_id",
            "segments", "aspect_ratio", "resolution", "background", "emotion", "movement", "gaze", "callback_url", "callback_id");
        if (request.AspectRatio != null) Default(fields, "aspect_ratio", request.AspectRatio);
        if (request.Resolution != null) Default(fields, "resolution", request.Resolution);
        if (StringOption(fields, "aspect_ratio") is not (null or "16:9" or "9:16") || StringOption(fields, "resolution") is not (null or "720p" or "1080p")
            || StringOption(fields, "background") is not (null or "original" or "transparent")) throw new ProviderRequestException("Unsupported Voizum avatar video format.");
        var references = request.InputReferences?.ToArray() ?? [];
        if (references.Length > 0)
        {
            if (references.Length != 1 || Family(references[0]) != "audio" || fields.ContainsKey("audio_url"))
                throw new ProviderRequestException("Expected a single hosted avatar audio reference.");
            Set(fields, "audio_url", Input(references[0], "audio", allowInline: false));
        }
        if (fields.TryGetValue("segments", out var segments))
        {
            if (segments.ValueKind != JsonValueKind.Array || segments.GetArrayLength() is < 1 or > 20
                || fields.Keys.Any(k => k is "avatar_id" or "scene" or "voice_id" or "script" or "audio_id" or "audio_url" or "voice_settings"))
                throw new ProviderRequestException("Use either 1–20 avatar segments or one avatar, not both.");
            foreach (var segment in segments.EnumerateArray()) ValidateSegment(segment);
        }
        else
        {
            if (!fields.ContainsKey("audio_url") && !fields.ContainsKey("audio_id")) Default(fields, "script", request.Prompt);
            ValidateSegment(JsonSerializer.SerializeToElement(fields));
        }
        return JsonContent.Create(fields);
    }

    private static void ValidateSegment(JsonElement segment)
    {
        bool Has(string field) => !string.IsNullOrWhiteSpace(String(segment, field));
        var script = Has("script");
        if (!Has("avatar_id") || script != Has("voice_id") || (script ? 1 : 0) + (Has("audio_id") ? 1 : 0) + (Has("audio_url") ? 1 : 0) != 1)
            throw new ProviderRequestException("Voizum requires avatar_id and exactly one of script with voice_id, audio_id or audio_url.");
        if (Has("audio_url")) RequireHttps(String(segment, "audio_url"));
    }
}
