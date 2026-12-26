using System.Buffers.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class FastRouterProvider : IVideoProvider
{
    private const string VideoPrefix = "frv1_";
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "prompt", "stream", "n", "fps", "inputReferences", "frameImages" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("FastRouter video requires a prompt.");
        var fields = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(fields, "model", request.Model);
        Set(fields, "prompt", request.Prompt);
        if (request.Duration is { } duration) NativeVideoMedia.Default(fields, "length", duration);
        if (request.Resolution is { } resolution) NativeVideoMedia.Default(fields, "resolution", resolution);
        if (request.AspectRatio is { } ratio) NativeVideoMedia.Default(fields, "aspectRatio", ratio);
        if (request.Seed is { } seed) NativeVideoMedia.Default(fields, "seed", seed);
        if (request.GenerateAudio is { } audio) NativeVideoMedia.Default(fields, "generateAudio", audio);

        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.InputReferences?.Any() == true) warnings.Add(new { type = "unsupported", feature = "inputReferences" });
        if (request.FrameImages?.Any() == true) warnings.Add(new { type = "unsupported", feature = "frameImages" });
        if (request.Image is { } image && !fields.ContainsKey("image"))
        {
            var value = image is VideoFileUrl url ? url.Url : image.Data;
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0)
                Set(fields, "image", value);
            else warnings.Add(new { type = "unsupported", feature = "image", details = "FastRouter requires an image URL." });
        }

        var key = ApiKey();
        using var content = JsonContent.Create(fields, options: Json);
        var raw = await SendMediaAsync(HttpMethod.Post, "videos", content, key, headers, ct);
        var id = Scalar(Property(raw.Body, "data"), "taskId") ?? Scalar(raw.Body, "taskId") ?? Scalar(raw.Body, "id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("FastRouter returned no valid video task ID.");
        var job = new VideoJob(id!, request.Model);
        return new() { Operation = VideoPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(job, Json)),
            Warnings = warnings, ProviderMetadata = Metadata(Id, SafeResult(raw.Body, key)), Response = VideoResponse(job, raw) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ReadVideoJob(operation);
        var key = ApiKey();
        using var content = JsonContent.Create(new { taskId = job.TaskId, model = job.Model }, options: Json);
        var raw = await SendMediaAsync(HttpMethod.Post, "getAsyncResponse", content, key, headers, ct);
        var payload = Property(raw.Body, "data");
        var generations = Array(Property(payload, "generations")).ToArray();
        var status = String(payload, "status") ?? String(raw.Body, "status");
        if (string.IsNullOrWhiteSpace(status))
        {
            var states = generations.Select(item => String(item, "status")).OfType<string>().ToArray();
            status = states.Any(Failed) ? "failed" : states.Length > 0 && states.All(Completed) ? "completed" : null;
        }
        var assets = generations.Select(item => String(item, "bytesBase64Encoded") is { Length: > 0 } data
            ? new Asset(data, false) : String(item, "url") is { Length: > 0 } url ? new Asset(url, true) : null).OfType<Asset>().ToArray();
        if (assets.Length == 0) assets = AssetUrls(raw.Body).ToArray();
        var safe = SafeMediaResult(raw.Body, key, MediaValues(raw.Body, generations, "bytesBase64Encoded"));
        var metadata = Metadata(Id, safe);
        var response = VideoResponse(job, raw);
        if (Failed(status)) return new VideoOperationErrorResult { Error = ProviderErrorText.Sanitize(String(safe, "message")
                ?? String(safe, "error"), [key]) ?? "FastRouter video generation failed.", Response = response, ProviderMetadata = metadata };
        if (!Completed(status)) return new VideoOperationPendingResult { Response = response, ProviderMetadata = metadata };
        if (assets.Length == 0) return new VideoOperationErrorResult { Error = "FastRouter completed without a video.", Response = response, ProviderMetadata = metadata };

        using var delivery = CreateClient(Assets);
        var remaining = NativeVideoMedia.InlineLimit;
        var videos = new List<VideoOperationVideoData>();
        foreach (var asset in assets)
        {
            var fallback = asset.Url && Uri.TryCreate(asset.Value, UriKind.Absolute, out var uri)
                && uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4";
            var (data, mime) = await InlineAsync(delivery, asset, fallback, key, remaining, ct);
            remaining -= InlineLength(data, remaining);
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = videos, Response = response, ProviderMetadata = metadata };
    }

    private static HeaderResponseData VideoResponse(VideoJob job, MediaResult raw) => new()
    {
        Timestamp = DateTime.UtcNow, ModelId = job.Model is null ? Id : $"{Id}/{job.Model}",
        Headers = raw.Headers
    };

    private static VideoJob ReadVideoJob(string operation)
    {
        if (operation.Length <= 4096)
        {
            if (!operation.StartsWith(VideoPrefix, StringComparison.Ordinal))
            {
                if (NativeVideoMedia.ValidId(operation)) return new(operation, null);
            }
            else try
            {
                if (JsonSerializer.Deserialize<VideoJob>(Base64Url.DecodeFromChars(operation.AsSpan(VideoPrefix.Length)), Json) is { } job
                    && NativeVideoMedia.ValidId(job.TaskId) && job.Model is { Length: > 0 and <= 512 }
                    && !job.Model.Any(char.IsControl)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        }
        throw new ProviderRequestException("Invalid FastRouter video operation.");
    }

    private sealed record VideoJob(string TaskId, string? Model);
}
