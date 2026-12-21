using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.InferenceClub;

internal sealed partial class InferenceClubProvider
{
    private const string VideoPrefix = "icv1_";
    private static readonly HashSet<string> VideoControls = new(NativeVideoMedia.Controls, StringComparer.OrdinalIgnoreCase)
        { "prompt", "resolution", "aspectRatio", "generateAudio" };

    public Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => MediaDeadlineAsync(async token =>
        {
            if (request.N is not (null or 1) || request.InputReferences?.Any() == true)
                throw new ProviderRequestException("InferenceClub generates one video and accepts a first-frame image instead of input references.", 422);
            var frames = request.FrameImages?.Take(2).ToArray() ?? [];
            if (frames.Length > 1 || frames.Any(frame => frame?.FrameType != "first_frame" || frame.Image is null)
                || frames.Length == 1 && request.Image is not null)
                throw new ProviderRequestException("Supply at most one InferenceClub first-frame image.", 422);
            if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("InferenceClub requires a video prompt.");
            var body = ReadScoped(Id, request.ProviderOptions, VideoControls);
            Set(body, "model", request.Model);
            Set(body, "prompt", request.Prompt);
            SetIfPresent(body, "duration", request.Duration);
            SetIfPresent(body, "fps", request.Fps);
            SetIfPresent(body, "seed", request.Seed);
            if (request.Resolution is { } resolution)
            {
                if (resolution.Split('x') is not [var w, var h] || !int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var width)
                    || !int.TryParse(h, NumberStyles.None, CultureInfo.InvariantCulture, out var height) || width <= 0 || height <= 0)
                    throw new ProviderRequestException("InferenceClub video resolution must be WIDTHxHEIGHT.");
                Set(body, "width", width);
                Set(body, "height", height);
            }
            if ((request.Image ?? frames.FirstOrDefault()?.Image) is { } image)
            {
                if (body.ContainsKey("image")) throw new ProviderRequestException("Supply the first frame as an attachment or native image option, not both.");
                if (image.Type is "file_id" or "fileId") throw new ProviderRequestException("InferenceClub does not accept a video file ID as a first frame.");
                var (data, mime) = await ImageInputAsync(image is VideoFileUrl url ? url.Url : image.Data, image.MediaType, ImageLimit, token);
                Set(body, "image", $"data:{mime};base64,{data}");
            }
            NativeVideoMedia.Default(body, "async", true);
            NativeVideoMedia.Default(body, "delivery", "url");
            var key = ApiKey();
            using var client = CreateClient();
            using var upstream = await SendAsync(client, HttpMethod.Post, "videos/generations", JsonBody(body), "Bearer", key, headers, token);
            JsonElement raw;
            string id;
            if (upstream.Content.Headers.ContentType?.MediaType == "video/mp4")
            {
                id = upstream.Headers.TryGetValues("X-Inference-Request-Id", out var values) ? values.FirstOrDefault() ?? "" : "";
                if (!NativeVideoMedia.ValidId(id)) throw new JsonException("InferenceClub returned video without a valid request ID.");
                raw = JsonSerializer.SerializeToElement(new { id }, Json);
            }
            else
            {
                raw = await MediaJsonAsync(upstream, token);
                id = JobId(raw);
            }
            return new VideoOperationStartResult
            {
                Operation = VideoPrefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id, request.Model), Json)),
                ProviderMetadata = Metadata(Id, SafeVideoResult(raw, key)), Response = VideoResponseInfo(request.Model),
                Warnings = request.AspectRatio is null && request.GenerateAudio is null ? []
                    : [new { type = "unsupported", feature = "aspectRatio/generateAudio", details = "Use native InferenceClub video options." }]
            };
        }, ct);

    public Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => MediaDeadlineAsync<VideoOperationStatusResult>(async token =>
        {
            var job = ParseVideoJob(operation);
            var key = ApiKey();
            using var client = CreateClient();
            var raw = await GetJobAsync(client, job.Id, key, headers, token);
            var metadata = Metadata(Id, SafeVideoResult(raw, key));
            var info = VideoResponseInfo(job.Model);
            switch (String(raw, "status"))
            {
                case "QUEUED" or "PROCESSING": return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = info };
                case "FAILED" or "CANCELED": return new VideoOperationErrorResult { Error = JobFailure(raw, key), ProviderMetadata = metadata, Response = info };
                case "PROCESSED": break;
                default: throw new JsonException("InferenceClub returned an unexpected video job status.");
            }
            var videos = new List<VideoOperationVideoData>();
            var remaining = NativeVideoMedia.InlineLimit;
            foreach (var output in Outputs(raw).Where(item => String(item, "kind") == "video"))
            {
                var url = String(output, "url") ?? throw new JsonException("InferenceClub returned video without an asset URL.");
                var (data, mime) = await DownloadAsync(url, "video/mp4", remaining, key, token);
                if (!Base64.IsValid(data, out var length) || (remaining -= length) < 0) throw new JsonException("Invalid InferenceClub video data.");
                videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
            }
            if (videos.Count == 0) throw new JsonException("InferenceClub job did not return video.");
            return new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = metadata, Response = info };
        }, ct);

    private static VideoJob ParseVideoJob(string value)
    {
        if (value is { Length: > 5 and <= 4096 } && value.StartsWith(VideoPrefix, StringComparison.Ordinal))
        {
            try
            {
                if (JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(value[VideoPrefix.Length..]), Json) is { } job
                    && NativeVideoMedia.ValidId(job.Id) && job.Model is { Length: > 0 and <= 512 }
                    && !string.IsNullOrWhiteSpace(job.Model) && !job.Model.Any(char.IsControl)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        }
        throw new ProviderRequestException("Invalid InferenceClub video operation ID.");
    }

    private static JsonElement SafeVideoResult(JsonElement raw, string key)
        => SafeMediaResult(raw, key, Array(Property(raw, "media")).Concat(Array(Property(raw, "data")))
            .SelectMany(item => new[] { String(item, "url"), String(item, "b64_json") }).OfType<string>());

    private static HeaderResponseData VideoResponseInfo(string model) => new() { Timestamp = DateTime.UtcNow, ModelId = $"{Id}/{model}" };
    private sealed record VideoJob(string Id, string Model);
}
