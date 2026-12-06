using System.Buffers.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AppNZProvider
{
    private const string VideoPath = "v1/videos/";
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "stream" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("AppNZ requires a video prompt.");
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        var path = TakeKind(fields) switch
        {
            null or "generation" or "generations" or "video" => "generations",
            "edit" or "edits" => "edits", "extension" or "extensions" => "extensions",
            _ => throw new ProviderRequestException("AppNZ video generationType must be generation, edit, or extension.", 422)
        };
        if (request.N is not (null or 1) || request.Fps is not null || request.Seed is not null || request.Resolution is not null
            || request.GenerateAudio is not null || request.FrameImages?.Any() == true)
            throw new ProviderRequestException("Use raw AppNZ options for model-specific video controls.", 422);

        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "prompt", request.Prompt);
        var references = request.InputReferences?.ToArray() ?? [];
        if (path == "generations")
        {
            if (request.Duration is { } duration) NativeMediaOptions.Set(fields, "duration", duration);
            if (request.AspectRatio is { } ratio) NativeMediaOptions.Set(fields, "aspect_ratio", ratio);
            if (request.Image is not null && references.Length > 0)
                throw new ProviderRequestException("Supply either image or inputReferences for AppNZ video generation.");
            if (request.Image is not null)
            {
                RemoveField("image_urls");
                NativeMediaOptions.Set(fields, "image_url", VideoInput(request.Image, video: false));
            }
            else if (references.Length > 0)
            {
                RemoveField("image_url");
                NativeMediaOptions.Set(fields, "image_urls", references.Select(file => VideoInput(file, video: false)).ToArray());
            }
        }
        else
        {
            if (request.Image is not null || request.AspectRatio is not null || references.Length > 1 || path == "edits" && request.Duration is not null)
                throw new ProviderRequestException("AppNZ video edits and extensions accept a single source video; duration is supported for extensions only.", 422);
            if (request.Duration is { } duration) NativeMediaOptions.Set(fields, "duration", duration);
            if (references is [var video]) NativeMediaOptions.Set(fields, "video", new { url = VideoInput(video, video: true) });
            ValidateInputUrl(String(fields.GetValueOrDefault("video"), "url"));
        }

        using var client = CreateClient();
        var key = ApiKey();
        var raw = await SendJsonAsync(client, key, HttpMethod.Post, VideoPath + path, fields, headers, ct);
        var url = MediaUrl(raw, "video");
        var id = JobId(raw);
        if (url is null && !ValidReference(id) && !JobTerminal(raw)) throw new JsonException("AppNZ returned no video or valid job ID.");

        // The gateway protects this reference before returning it. Keep immediate results stateless.
        var inline = url is not null || JobTerminal(raw) ? (JsonElement?)raw : null;
        if (inline?.GetRawText().Length > 48000)
        {
            if (!ValidReference(id)) throw new JsonException("AppNZ returned an oversized inline job without a pollable ID.");
            inline = null;
        }
        var operation = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id, inline), Json));
        return new() { Operation = operation, ProviderMetadata = MediaMetadata(raw, key, url), Response = new() { Timestamp = DateTime.UtcNow } };

        void RemoveField(string name)
        {
            foreach (var alias in fields.Keys.Where(field => field.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray()) fields.Remove(alias);
        }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (operation.Length is 0 or > 262144) throw new ProviderRequestException("Invalid AppNZ video reference.");
        VideoJob job;
        try { job = JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(operation), Json) ?? throw new JsonException(); }
        catch (Exception ex) when (ex is FormatException or JsonException) { throw new ProviderRequestException("Invalid AppNZ video reference."); }
        var key = ApiKey();
        JsonElement raw;
        if (job.Inline is { ValueKind: JsonValueKind.Object } inline) raw = inline;
        else
        {
            if (!ValidReference(job.Id)) throw new ProviderRequestException("Invalid AppNZ video job ID.");
            using var client = CreateClient();
            raw = await SendJsonAsync(client, key, HttpMethod.Get, VideoPath + Uri.EscapeDataString(job.Id!), null, headers, ct);
            if (JobId(raw) is { } returned && returned != job.Id) throw new JsonException("AppNZ returned a different video job.");
        }

        var url = MediaUrl(raw, "video");
        VideoOperationStatusResult result;
        if (JobFailed(raw) || (url is null && JobTerminal(raw)))
            result = new VideoOperationErrorResult { Error = JobFailed(raw) ? "AppNZ video generation failed." : "AppNZ video completed without a video URL." };
        else if (url is null) result = new VideoOperationPendingResult();
        else
        {
            var (data, mime) = await DownloadAsync(url, "video", ct);
            result = new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }] };
        }
        result.ProviderMetadata = MediaMetadata(raw, key, url);
        result.Response = new() { Timestamp = DateTime.UtcNow };
        return result;
    }

    private static string VideoInput(VideoFile file, bool video)
    {
        var prefix = video ? "video/" : "image/";
        if (file.MediaType is { } type && !type.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException($"AppNZ expects {prefix.TrimEnd('/')} input.", 422);
        if (file is VideoFileUrl url) return ValidateInputUrl(url.Url);
        if (video) throw new ProviderRequestException("AppNZ video edits and extensions require a source video URL.", 422);
        var data = file.Data ?? throw new ProviderRequestException("Missing AppNZ video reference image.");
        if (data.Length > MediaLimit * (4L / 3.0) + 256) throw new ProviderRequestException("AppNZ reference image is too large.", 413);
        if (!data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) data = $"data:{file.MediaType};base64,{data}";
        var comma = data.IndexOf(',');
        if (comma is < 18 or > 256 || !data.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || !data.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase) || data.Length == comma + 1
            || !Base64.IsValid(data.AsSpan(comma + 1))) throw new ProviderRequestException("Invalid AppNZ inline reference image.");
        return data;
    }

    private static string ValidateInputUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 ? url! : throw new ProviderRequestException("AppNZ requires an HTTPS media URL without credentials.", 422);

    private sealed record VideoJob(string? Id, JsonElement? Inline);
}
