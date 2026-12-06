using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class EverypixelLabsProvider : IVideoProvider
{
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "duration", "fps", "n" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("EverypixelLabs video requires a prompt.");
        if (request.Duration is not > 0) throw new ProviderRequestException("EverypixelLabs video requires a positive duration.");
        var payload = ReadScoped(Id, request.ProviderOptions, VideoFields);
        Set(payload, "model", request.Model);
        Set(payload, "prompt", request.Prompt);
        Set(payload, "duration", request.Duration.Value);
        if (request.Resolution is { } resolution) Set(payload, "resolution", resolution);
        if (request.AspectRatio is { } ratio) Set(payload, "aspect_ratio", ratio);
        if (request.GenerateAudio is { } audio) Set(payload, "generate_audio", audio);
        if (request.Seed is { } seed) Set(payload, "seed", seed);
        var first = request.Image;
        VideoFile? last = null;
        foreach (var frame in request.FrameImages ?? [])
        {
            switch (frame.FrameType.ToLowerInvariant())
            {
                case "first_frame" or "firstframe" when first is null: first = frame.Image; break;
                case "last_frame" or "lastframe" when last is null: last = frame.Image; break;
                default: throw new ProviderRequestException("EverypixelLabs accepts one first frame and one last frame.", 422);
            }
        }
        if (first is not null) Set(payload, "image_url", VideoInput(first));
        if (last is not null) Set(payload, "image_last_url", VideoInput(last));
        var references = request.InputReferences ?? [];
        var images = references.Where(file => file.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true).Select(VideoInput).ToArray();
        var videos = references.Where(file => file.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true).Select(VideoInput).ToArray();
        if (images.Length > 0) Set(payload, "reference_image_urls", images);
        if (videos.Length > 0) Set(payload, "reference_video_urls", videos);
        var job = await SubmitAsync("video_generate", payload, headers, ct);
        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        return new() { Operation = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoTask(job.Id!, request.Model), Json)),
            Warnings = warnings, ProviderMetadata = TaskMetadata(job.Id!, job, job), Response = JobResponse(job, request.Model) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        _ = RequiredKey(credentials, Id);
        var task = DecodeOperation(operation);
        var job = await StatusAsync(task.TaskId, ct);
        var response = JobResponse(job, task.Model);
        var metadata = TaskMetadata(task.TaskId, job);
        if (job.Failed) return new VideoOperationErrorResult { Error = "EverypixelLabs video task failed.", Response = response, ProviderMetadata = metadata };
        if (!job.Succeeded) return new VideoOperationPendingResult { Response = response, ProviderMetadata = metadata };
        if (OutputUrls(job).FirstOrDefault() is not { } uri)
            return new VideoOperationErrorResult { Error = "EverypixelLabs returned no video output.", Response = response, ProviderMetadata = metadata };

        using var delivery = clients.CreateClient(Assets);
        var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
            { ".webm" => "video/webm", ".mov" => "video/quicktime", _ => "video/mp4" };
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, uri.AbsoluteUri, fallback, VideoLimit, ct);
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }], Response = response, ProviderMetadata = metadata };
    }

    private static string VideoInput(VideoFile file) => MediaInput(file is VideoFileUrl url ? url.Url : file.Data, file.MediaType ?? "image/png");

    private static HeaderResponseData JobResponse(Job job, string model)
        => new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = job.Headers };

    private static VideoTask DecodeOperation(string operation)
    {
        try
        {
            if (operation.Length <= 4096 && JsonSerializer.Deserialize<VideoTask>(WebEncoders.Base64UrlDecode(operation), Json) is { } task
                && ValidTaskId(task.TaskId) && !string.IsNullOrWhiteSpace(task.Model)) return task;
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid EverypixelLabs video operation.");
    }

    private sealed record VideoTask(string TaskId, string Model);
}
