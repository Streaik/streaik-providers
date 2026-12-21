using System.Buffers.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class TokenLabProvider
{
    private const string OperationPrefix = "tlv1_";
    private const int VideoLimit = NativeVideoMedia.InlineLimit;
    private static readonly HashSet<string> VideoControls = new(NativeVideoMedia.Controls, StringComparer.OrdinalIgnoreCase)
        { "prompt", "task_id", "operation" };
    private sealed record VideoJob(string TaskId, string Model);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("TokenLab requires a video prompt.");
        var body = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(body, "model", request.Model);
        Set(body, "prompt", request.Prompt);
        SetIf("resolution", request.Resolution);
        SetIf("aspect_ratio", request.AspectRatio);
        SetIf("duration", request.Duration);
        SetIf("fps", request.Fps);
        SetIf("seed", request.Seed);
        SetIf("n", request.N);
        SetIf("generate_audio", request.GenerateAudio);
        if (request.Image is { } image) Set(body, "image", NativeVideoMedia.Input(image, "image", allowInline: true));
        if (request.InputReferences?.Any() == true)
            Set(body, "input_references", request.InputReferences.Select(file => NativeVideoMedia.Input(file,
                NativeVideoMedia.Family(file) ?? "image", allowInline: true)).ToArray());
        if (request.FrameImages?.Any() == true)
            Set(body, "frame_images", request.FrameImages.Select(frame => new { frame_type = frame.FrameType,
                image = NativeVideoMedia.Input(frame.Image, "image", allowInline: true) }).ToArray());

        var key = ApiKey();
        var started = await SendTaskAsync(HttpMethod.Post, "v1/videos/generations", JsonBody(body), key, headers, VideoLimit, ct);
        if (started.Failed) throw new ProviderRequestException(TaskError(started, key), 502);
        var id = ReadTaskId(started.Body) ?? throw new JsonException("TokenLab returned no video task ID.");
        var job = new VideoJob(id, request.Model);
        return new()
        {
            Operation = OperationPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(job, Json)), Warnings = [],
            ProviderMetadata = Metadata(Id, new { taskId = id, create = SafeTask(started, key, "video") }), Response = VideoResponse(job, started)
        };

        void SetIf<T>(string field, T value) { if (value is not null) Set(body, field, value); }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ParseOperation(operation);
        var key = ApiKey();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var task = await SendTaskAsync(HttpMethod.Get, TaskPrefix + job.TaskId, null, key, headers, VideoLimit, deadline.Token);
            var response = VideoResponse(job, task);
            var metadata = Metadata(Id, new { taskId = job.TaskId, status = task.Status, response = SafeTask(task, key, "video") });
            if (task.Failed) return new VideoOperationErrorResult { Error = TaskError(task, key), Response = response, ProviderMetadata = metadata };
            var assets = Outputs(task.Body, "video").DistinctBy(asset => asset.Value).ToArray();
            if (!task.Completed && assets.Length == 0) return new VideoOperationPendingResult { Response = response, ProviderMetadata = metadata };
            if (assets.Length == 0) return new VideoOperationErrorResult { Error = "TokenLab completed without video.", Response = response, ProviderMetadata = metadata };

            using var delivery = CreateClient(Assets);
            var remaining = VideoLimit;
            var videos = new List<VideoOperationVideoData>();
            foreach (var (value, _) in assets)
            {
                var fallback = Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https"
                    ? Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
                      { ".webm" => "video/webm", ".mov" => "video/quicktime", _ => "video/mp4" } : "video/mp4";
                var asset = await InlineAsync(delivery, value, fallback, key, remaining, deadline.Token);
                remaining -= asset.Bytes;
                videos.Add(new() { Type = "base64", Data = asset.Data, MediaType = asset.Mime });
            }
            return new VideoOperationCompletedResult { Videos = videos, Response = response, ProviderMetadata = metadata };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("TokenLab video retrieval timed out.", 504);
        }
    }

    private static VideoJob ParseOperation(string operation)
    {
        if (operation.Length <= 2048 && operation.StartsWith(OperationPrefix, StringComparison.Ordinal))
            try
            {
                if (JsonSerializer.Deserialize<VideoJob>(Base64Url.DecodeFromChars(operation.AsSpan(OperationPrefix.Length)), Json) is { } job
                    && NativeVideoMedia.ValidId(job.TaskId) && job.Model is { Length: > 0 and <= 512 } && !job.Model.Any(char.IsControl)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid TokenLab video operation.");
    }

    private static HeaderResponseData VideoResponse(VideoJob job, TaskResult task)
        => new() { ModelId = job.Model, Timestamp = DateTime.UtcNow, Headers = task.Headers };
}
