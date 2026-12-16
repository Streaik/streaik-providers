using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class APIPodProvider : IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider
{
    private const int VideoInlineLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "quality", "style", "stream", "partial_images", "response_format", "callback_url", "image_urls" };
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "duration", "resolution", "aspect_ratio", "generate_audio", "callback_url", "image_urls", "video_urls", "audio_urls" };

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(model.Contains("image", StringComparison.OrdinalIgnoreCase)
            || model.Contains("seedream", StringComparison.OrdinalIgnoreCase)
            || model.Contains("banana", StringComparison.OrdinalIgnoreCase)
            || model.Contains("qwen-image", StringComparison.OrdinalIgnoreCase));

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CreateImageTaskAsync(request.Model, request.Prompt, request.Size, request.N, request.Quality, request.Style,
            request.AdditionalProperties, null, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CreateImageTaskAsync(request.Model, request.Prompt, request.Size, request.N, request.Quality, null,
            request.AdditionalProperties, request, headers, ct);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        yield return await CompatibleImageGeneration.CompleteAsStreamAsync(delivery, await GenerateImageAsync(request, headers, ct), false, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        yield return await CompatibleImageGeneration.CompleteAsStreamAsync(delivery, await EditImageAsync(request, headers, ct), true, ct);
    }

    private async Task<OpenAIImagesResponse> CreateImageTaskAsync(string model, string prompt, string? size, int? n, string? quality, string? style,
        IReadOnlyDictionary<string, JsonElement>? options, OpenAIImageEditRequest? edit, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.Read(Id, options, ImageFields);
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "prompt", prompt);
        if (n is { } count) NativeMediaOptions.Set(payload, "n", count);
        if (!string.IsNullOrWhiteSpace(size)) NativeMediaOptions.Set(payload, "size", size);
        if (!string.IsNullOrWhiteSpace(quality)) NativeMediaOptions.Set(payload, "quality", quality);
        if (!string.IsNullOrWhiteSpace(style)) NativeMediaOptions.Set(payload, "style", style);
        if (edit is not null)
        {
            if (edit.Mask is not null || edit.MaskFile is not null)
                throw new ProviderRequestException("APIPod image edits do not support masks.", 422);
            var images = new List<string>();
            foreach (var image in edit.Images ?? [])
                if (image.ImageUrl is { Length: > 0 } value) images.Add(value);
            if (edit.ImageFiles is { Length: > 0 })
                throw new ProviderRequestException("APIPod image edits require image URLs or data URLs; file uploads are not supported.", 422);
            if (images.Count == 0) throw new ProviderRequestException("APIPod image edits require at least one source image.", 422);
            NativeMediaOptions.Set(payload, "image_urls", images);
        }

        var (submit, submitHeaders) = await SubmitTaskAsync("images/generations", payload, headers, ct);
        var taskId = TaskId(submit);
        if (!NativeVideoMedia.ValidId(taskId)) throw new JsonException("APIPod returned no valid image task ID.");
        var (taskPayload, taskHeaders) = await PollTaskAsync($"images/status/{Uri.EscapeDataString(taskId!)}", headers, ct);
        var task = TaskData(taskPayload);
        var status = String(task, "status")?.ToLowerInvariant();
        if (status is not "completed")
            throw new ProviderRequestException(TaskError(task), status is "pending" or "processing" ? 504 : 422);
        var urls = Outputs(task);
        if (urls.Length == 0) throw new JsonException("APIPod completed without image URLs.");

        var result = new OpenAIImagesResponse
        {
            Created = Unix(Property(task, "completed_at")) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Data =
            [
#pragma warning disable CS0618
                .. urls.Select(url => new OpenAIImageData { Url = url })
#pragma warning restore CS0618
            ],
            OutputFormat = "png",
            Size = size,
            Quality = quality,
            Usage = Property(task, "usage").ValueKind == JsonValueKind.Object ? Property(task, "usage").Deserialize<OpenAIImageUsage>(Json) : null,
            AdditionalProperties = new()
            {
                ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, new
                {
                    submission = NativeMediaOptions.SafeResult(submit, ApiKey()),
                    task = NativeMediaOptions.SafeMediaResult(task, ApiKey(), urls)
                }), Json),
                ["responseHeaders"] = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["submit"] = submitHeaders,
                    ["task"] = taskHeaders
                }, Json)
            }
        };
        using var delivery = CreateClient(Assets);
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        return result;
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("APIPod video requests require a prompt.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        if (request.Duration is { } duration) NativeMediaOptions.Set(payload, "duration", duration);
        if (!string.IsNullOrWhiteSpace(request.Resolution)) NativeMediaOptions.Set(payload, "resolution", request.Resolution);
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) NativeMediaOptions.Set(payload, "aspect_ratio", request.AspectRatio);
        if (request.GenerateAudio is { } generateAudio) NativeMediaOptions.Set(payload, "generate_audio", generateAudio);
        if (request.Image is { } image) NativeMediaOptions.Set(payload, "image_urls", new[] { VideoReference(image, "image") });
        if (request.InputReferences?.Any() == true || request.FrameImages?.Any() == true)
            throw new ProviderRequestException("APIPod video currently supports a single primary image reference.", 422);
        var (submit, upstream) = await SubmitTaskAsync("videos/generations", payload, headers, ct);
        var taskId = TaskId(submit);
        if (!NativeVideoMedia.ValidId(taskId)) throw new JsonException("APIPod returned no valid video task ID.");
        return new()
        {
            Operation = taskId!,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, new { submission = NativeMediaOptions.SafeResult(submit, ApiKey()) }),
            Response = new()
            {
                ModelId = request.Model,
                Timestamp = DateTime.UtcNow,
                Headers = upstream.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase)
            }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid APIPod video operation.");
        var (taskPayload, upstream) = await ReadTaskAsync($"videos/status/{Uri.EscapeDataString(operation)}", headers, ct);
        var task = TaskData(taskPayload);
        var response = new HeaderResponseData
        {
            ModelId = String(task, "model") ?? Id,
            Timestamp = DateTime.UtcNow,
            Headers = upstream
        };
        var urls = Outputs(task);
        var metadata = NativeMediaOptions.Metadata(Id, new { task = NativeMediaOptions.SafeMediaResult(task, ApiKey(), urls) });
        var status = String(task, "status")?.ToLowerInvariant();
        if (status is "failed" or "error" or "cancelled" or "canceled")
            return new VideoOperationErrorResult { Error = TaskError(task), ProviderMetadata = metadata, Response = response };
        if (status is not "completed")
            return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (urls.Length == 0)
            return new VideoOperationErrorResult { Error = "APIPod completed without video URLs.", ProviderMetadata = metadata, Response = response };
        using var delivery = CreateClient(Assets);
        var remaining = VideoInlineLimit;
        var videos = new List<VideoOperationVideoData>();
        foreach (var url in urls)
        {
            var fallback = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
                ? "video/webm" : "video/mp4";
            var output = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, remaining, ct);
            remaining -= output.Data.Length / 4 * 3 - (output.Data.EndsWith("==", StringComparison.Ordinal) ? 2 : output.Data.EndsWith('=') ? 1 : 0);
            videos.Add(new() { Type = "base64", Data = output.Data, MediaType = output.Mime });
        }
        return new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = metadata, Response = response };
    }

    private async Task<(JsonElement Body, Dictionary<string, string?> Headers)> SubmitTaskAsync(string path, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, path, JsonContent.Create(payload, options: Json), "Bearer", ApiKey(), headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        if (Property(body, "code").ValueKind == JsonValueKind.Number && Property(body, "code").TryGetInt32(out var code) && code >= 400)
            throw new ProviderRequestException(String(body, "message") ?? "APIPod task creation failed.", code);
        return (body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    private async Task<(JsonElement Body, Dictionary<string, string?> Headers)> ReadTaskAsync(string path,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", ApiKey(), headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        return (body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    private async Task<(JsonElement Body, Dictionary<string, string?> Headers)> PollTaskAsync(string path,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var delay = 2000;
        while (true)
        {
            var (body, responseHeaders) = await ReadTaskAsync(path, headers, timeout.Token);
            var status = String(TaskData(body), "status")?.ToLowerInvariant();
            if (status is "completed" or "failed" or "error" or "cancelled" or "canceled")
                return (body, responseHeaders);
            if (status is null or "")
                throw new JsonException("APIPod task status was missing.");
            await Task.Delay(delay, timeout.Token);
            delay = Math.Min(delay * 2, 10000);
        }
    }

    private static JsonElement TaskData(JsonElement body)
        => Property(body, "data").ValueKind == JsonValueKind.Object ? Property(body, "data") : body;

    private static string? TaskId(JsonElement body)
    {
        var task = TaskData(body);
        return String(task, "task_id") ?? String(task, "id");
    }

    private static string[] Outputs(JsonElement task)
        => Array(Property(task, "result")).Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!).Where(url => !string.IsNullOrWhiteSpace(url))
            .Distinct(StringComparer.Ordinal).ToArray();

    private static string TaskError(JsonElement task)
        => String(task, "error_message") ?? String(task, "error") ?? String(task, "message") ?? "APIPod task failed.";

    private static long? Unix(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var unix) ? unix : null;

    private static string VideoReference(VideoFile file, string family)
        => NativeVideoMedia.Input(file, family, allowInline: false);
}
