using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class TrueOpenProvider : IVideoProvider
{
    internal const int PollSeconds = 3;

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.N is > 1 || request.Fps != null || request.GenerateAudio != null || request.AspectRatio != null || request.Resolution != null)
            throw new ProviderRequestException("Use a single TrueOpen video model with its native resolution, frame rate and audio settings.", 422);
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, NativeVideoMedia.Controls);
        NativeMediaOptions.Set(fields, "model", request.Model);
        if (request.Prompt is { Length: > 0 }) NativeMediaOptions.Set(fields, "prompt", request.Prompt);
        if (request.Duration is { } duration) NativeVideoMedia.Default(fields, "duration_seconds", duration);
        if (request.Seed is { } seed) NativeVideoMedia.Default(fields, "seed", seed);

        using var form = new MultipartFormDataContent();
        var supplied = new HashSet<string>(StringComparer.Ordinal);
        if (request.Image != null) AddInput(request.Image, "image");
        foreach (var frame in request.FrameImages ?? [])
        {
            if (frame.FrameType != "first_frame") throw new ProviderRequestException("TrueOpen accepts only a start frame.", 422);
            AddInput(frame.Image, "image");
        }
        foreach (var file in request.InputReferences ?? []) AddInput(file, NativeVideoMedia.Family(file));
        foreach (var field in new[] { "image", "audio", "reference_video" })
        {
            if (!fields.Remove(field, out var value)) continue;
            if (value.ValueKind != JsonValueKind.String) throw new ProviderRequestException($"Expected inline {field} data.", 422);
            var data = value.GetString()!;
            if (field == "audio" && !data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                ValidateClip(data, 5);
                if (!supplied.Add(field)) throw new ProviderRequestException("Duplicate audio.", 422);
                form.Add(new StringContent(data), field);
            }
            else AddInput(new VideoFile { Data = data }, field == "reference_video" ? "video" : field);
        }
        var entry = await FindAsync(request.Model, "video", ct);
        foreach (var field in new[] { "audio", "reference_video" })
            if (Property(entry, "requires_" + field).ValueKind == JsonValueKind.True && (!supplied.Contains("image") || !supplied.Contains(field)))
                throw new ProviderRequestException($"This TrueOpen video model requires a start image and {field}.", 422);
        AddFields(form, ToObject(fields));
        using var client = CreateClient();
        var job = await JsonAsync<JsonElement>(client, HttpMethod.Post, "videos", form, "Bearer", ApiKey(), headers, ct);
        var operation = String(job, "id");
        if (!NativeVideoMedia.ValidId(operation)) throw new JsonException("Invalid TrueOpen video job ID.");
        return new VideoOperationStartResult
        {
            Operation = operation!, Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow },
            ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(job, ApiKey()))
        };

        void AddInput(VideoFile file, string? family)
        {
            if (family is not ("image" or "audio" or "video") || file is VideoFileUrl)
                throw new ProviderRequestException("Use inline TrueOpen video inputs, not URLs.", 422);
            var field = family == "video" ? "reference_video" : family;
            if (!supplied.Add(field)) throw new ProviderRequestException($"Duplicate {field}.", 422);
            var uri = NativeVideoMedia.Input(file, family, true);
            if (family == "image") { AddDataImage(form, field, uri); return; }
            var comma = uri.IndexOf(',');
            if (comma is < 14 or > 64 || !uri.StartsWith($"data:{family}/", StringComparison.OrdinalIgnoreCase)
                || !uri[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException($"Expected inline {field} data.", 422);
            var mime = uri[5..(comma - 7)].ToLowerInvariant();
            var extension = mime switch
            {
                "audio/wav" or "audio/x-wav" => "wav", "audio/mpeg" or "audio/mp3" => "mp3", "audio/flac" => "flac",
                "audio/ogg" => "ogg", "audio/mp4" or "audio/m4a" or "audio/x-m4a" => "m4a", "audio/aac" => "aac",
                "video/mp4" => "mp4", "video/quicktime" => "mov", "video/webm" => "webm",
                _ => throw new ProviderRequestException("Unsupported TrueOpen clip format.", 415)
            };
            var data = uri[(comma + 1)..];
            ValidateClip(data, family == "audio" ? 5 : 10);
            AddFile(form, field, new MemoryStream(Convert.FromBase64String(data), false), mime, $"{field}.{extension}");
        }
    }

    private static void ValidateClip(string data, int megabytes)
    {
        if (!System.Buffers.Text.Base64.IsValid(data, out var length) || length == 0)
            throw new ProviderRequestException("Expected a base64 clip.", 422);
        if (length > megabytes * 1024 * 1024) throw new ProviderRequestException("TrueOpen clip is too large.", 413);
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid TrueOpen video job ID.");
        using var client = CreateClient();
        var path = "videos/" + operation;
        var job = await JsonAsync<JsonElement>(client, HttpMethod.Get, path, null, "Bearer", ApiKey(), headers, ct);
        var status = String(job, "status") ?? throw new JsonException("Missing TrueOpen video status.");
        VideoOperationStatusResult result = status switch
        {
            "failed" or "cancelled" or "expired" => new VideoOperationErrorResult
                { Error = NativeVideoMedia.Failure(job, ApiKey(), $"TrueOpen video job {status}.") },
            "completed" => await DownloadAsync(),
            _ => new VideoOperationPendingResult()
        };
        result.Response = new() { Timestamp = DateTime.UtcNow };
        // Requested duration and model limits are not billed seconds.
        result.ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(job, ApiKey()));
        return result;

        async Task<VideoOperationCompletedResult> DownloadAsync()
        {
            // Single-use ZDR buffer: one authenticated GET, no probes, range headers or URL fallback.
            using var response = await SendAsync(client, HttpMethod.Get, path + "/content", null, "Bearer", ApiKey(), new Dictionary<string, string>(), ct);
            if (response.Content.Headers.ContentType?.MediaType is not (null or "video/mp4" or "application/octet-stream"))
                throw new IOException("TrueOpen returned non-video content.");
            using var input = await response.Content.ReadAsStreamAsync(ct);
            var data = await BoundedBase64Async(input, NativeVideoMedia.InlineLimit, ct);
            if (data.Length == 0) throw new IOException("TrueOpen returned an empty video.");
            return NativeVideoMedia.Completed(data, "video/mp4");
        }
    }
}
