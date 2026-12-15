using System.Buffers.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class PiAPIProvider
{
    private const string OperationPrefix = "pav1_";
    private sealed record VideoJob(string TaskId, string Model);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("PiAPI requires a video prompt.");
        var key = ApiKey();
        var input = new Dictionary<string, JsonElement>();
        NativeMediaOptions.Set(input, "prompt", request.Prompt);
        SetIf(input, "duration", request.Duration);
        SetIf(input, "resolution", request.Resolution);
        SetIf(input, "aspect_ratio", request.AspectRatio);
        SetIf(input, "seed", request.Seed);

        var references = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (request.Image is { } image) AddReference(image);
        foreach (var reference in request.InputReferences ?? []) AddReference(reference);
        var frames = request.FrameImages?.ToArray() ?? [];
        foreach (var frame in frames) AddReference(frame.Image);
        foreach (var (family, values) in references) NativeMediaOptions.Set(input, family + "_urls", values);
        var mode = frames.Length > 0 && references.GetValueOrDefault("image")?.Count is 1 or 2 ? "first_last_frames"
            : references.Count > 0 ? "omni_reference" : "text_to_video";
        NativeMediaOptions.Set(input, "mode", mode);

        using var client = CreateClient();
        var task = await SubmitAsync(client, TaskPayload(request.Model, "txt2video", input, request.ProviderOptions, scoped: true), key, headers, ct);
        if (task.Failed) throw new ProviderRequestException(TaskError(task, key), 422);
        var job = new VideoJob(TaskId(task), request.Model);
        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.GenerateAudio is not null) warnings.Add(new { type = "unsupported", feature = "generateAudio", details = "Use PiAPI input options for model-specific audio settings." });
        return new() { Operation = OperationPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(job, Json)), Warnings = warnings,
            Response = VideoResponse(job), ProviderMetadata = VideoMetadata(task, key) };

        void AddReference(VideoFile file)
        {
            var family = NativeVideoMedia.Family(file) ?? "image";
            if (family is not ("image" or "audio" or "video")) throw new ProviderRequestException("PiAPI references must be images, audio, or video.", 422);
            if (!references.TryGetValue(family, out var values)) references[family] = values = [];
            values.Add(NativeVideoMedia.Input(file, family, allowInline: true));
        }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ParseOperation(operation);
        var key = ApiKey();
        using var client = CreateClient();
        var task = await ReadTaskAsync(client, job.TaskId, key, ct);
        var response = VideoResponse(job);
        var metadata = VideoMetadata(task, key);
        if (task.Failed) return new VideoOperationErrorResult { Error = TaskError(task, key), Response = response, ProviderMetadata = metadata };
        if (!task.Completed) return new VideoOperationPendingResult { Response = response, ProviderMetadata = metadata };

        using var delivery = CreateClient(Assets);
        var remaining = NativeVideoMedia.InlineLimit;
        var videos = new List<VideoOperationVideoData>();
        foreach (var output in Outputs(task.Raw, VideoOutputs).Distinct(StringComparer.Ordinal))
        {
            var fallback = Uri.TryCreate(output, UriKind.Absolute, out var uri) && uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
                ? "video/webm" : "video/mp4";
            var asset = await ReadAssetAsync(delivery, output, fallback, remaining, ct);
            remaining -= asset.Length;
            videos.Add(new() { Type = "base64", MediaType = asset.Mime, Data = asset.Data });
        }
        return videos.Count == 0 ? new VideoOperationErrorResult { Error = "PiAPI completed without video.", Response = response, ProviderMetadata = metadata }
            : new VideoOperationCompletedResult { Videos = videos, Response = response, ProviderMetadata = metadata };
    }

    private static VideoJob ParseOperation(string operation)
    {
        if (operation.Length is > 5 and <= 2048 && operation.StartsWith(OperationPrefix, StringComparison.Ordinal))
            try
            {
                if (JsonSerializer.Deserialize<VideoJob>(Base64Url.DecodeFromChars(operation.AsSpan(OperationPrefix.Length)), Json) is { } job
                    && NativeVideoMedia.ValidId(job.TaskId) && !string.IsNullOrWhiteSpace(job.Model)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid PiAPI operation.");
    }

    private static HeaderResponseData VideoResponse(VideoJob job) => new() { ModelId = job.Model, Timestamp = DateTime.UtcNow };
    private static Dictionary<string, JsonElement> VideoMetadata(MediaTask task, string key)
        => NativeMediaOptions.Metadata(Id, new { taskId = task.Id, status = task.Status, task = SafeTask(task, key) });
}
