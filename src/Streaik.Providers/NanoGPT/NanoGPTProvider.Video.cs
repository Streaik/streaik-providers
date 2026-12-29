using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class NanoGPTProvider : IVideoProvider
{
    private const string OperationPrefix = "ngv1_";
    private static readonly HashSet<string> VideoControls = new(NativeVideoMedia.Controls, StringComparer.OrdinalIgnoreCase)
        { "requestId", "runId", "operation" };

    private sealed record VideoJob(string Id, string Model);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(body, "model", request.Model);
        if (request.Prompt is { Length: > 0 } prompt) Set(body, "prompt", prompt);
        if (request.AspectRatio is { Length: > 0 } ratio) Set(body, "aspect_ratio", ratio);
        if (request.Resolution is { Length: > 0 } resolution) Set(body, "resolution", resolution);
        if (request.Duration is { } duration) Set(body, "duration", Convert.ToString(duration, CultureInfo.InvariantCulture));
        if (request.Seed is { } seed) Set(body, "seed", seed);
        if (request.Fps is { } fps) Set(body, "frames_per_second", fps);
        if (request.GenerateAudio is { } audio) Set(body, "generateAudio", audio);
        var references = request.InputReferences?.ToArray() ?? [];
        if ((request.Image ?? references.FirstOrDefault()) is { } initial)
        {
            var value = VideoInput(initial);
            body.Remove("imageUrl");
            body.Remove("imageDataUrl");
            Set(body, value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? "imageDataUrl" : "imageUrl", value);
        }
        var additional = references.Skip(request.Image is null ? 1 : 0).Select(VideoInput).ToArray();
        if (additional.Length > 0) Set(body, "referenceImages", additional);
        foreach (var frame in request.FrameImages ?? [])
            Set(body, string.Equals(frame.FrameType, "last_frame", StringComparison.OrdinalIgnoreCase) ? "lastFrameImage" : "firstFrameImage", VideoInput(frame.Image));

        var key = ApiKey();
        var (raw, response) = await SendVideoAsync(HttpMethod.Post, "generate-video", JsonContent.Create(body, options: Json), request.Model, key, headers, ct);
        var id = String(raw, "runId") ?? String(raw, "id");
        if (id is not { Length: > 0 and <= 256 }) throw new JsonException("NanoGPT returned no valid video run ID.");
        return new()
        {
            Operation = OperationPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id, request.Model))),
            ProviderMetadata = Metadata(Id, SafeResult(raw, key)), Response = response,
            Warnings = request.N is > 1 ? [new { type = "unsupported", feature = "n" }] : []
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ParseJob(operation);
        var key = ApiKey();
        var (raw, response) = await SendVideoAsync(HttpMethod.Get, "video/status?requestId=" + Uri.EscapeDataString(job.Id), null, job.Model, key, headers, ct);
        var root = Property(raw, "data") is { ValueKind: JsonValueKind.Object } nested ? nested : raw;
        var status = String(root, "status")?.Trim().ToUpperInvariant();
        var output = Property(root, "output");
        var video = Property(output, "video");
        var url = video.ValueKind == JsonValueKind.String ? video.GetString() : VideoUrl(video) ?? VideoUrl(output) ?? VideoUrl(root);
        var meta = Metadata(Id, SafeMediaResult(raw, key, url is null ? [] : [url]));
        if (status is "FAILED" or "CANCELED" or "CANCELLED" or "ERROR")
            return new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(root, key,
                ProviderErrorText.Sanitize(String(root, "userFriendlyError") ?? String(root, "message"), [key]) ?? "NanoGPT video generation failed."),
                ProviderMetadata = meta, Response = response };
        if (status is not ("COMPLETED" or "COMPLETE" or "SUCCEEDED" or "SUCCESS" or "DONE"))
            return new VideoOperationPendingResult { ProviderMetadata = meta, Response = response };
        if (string.IsNullOrWhiteSpace(url))
            return new VideoOperationErrorResult { Error = "NanoGPT completed the video without a result URL.", ProviderMetadata = meta, Response = response };

        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var inline = DecodeDataUrl(url, "video", NativeVideoMedia.InlineLimit);
            return Complete(inline.Data, inline.Mime);
        }

        using var delivery = CreateClient(Delivery);
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
        if (key.Length >= 8 && Uri.UnescapeDataString(url).Contains(key, StringComparison.Ordinal))
            throw new JsonException("NanoGPT returned a video asset URL containing the API credential.");
        var format = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch { ".webm" => "video/webm", ".mov" => "video/quicktime", _ => "video/mp4" };
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, format, NativeVideoMedia.InlineLimit, ct);
        if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new JsonException("NanoGPT returned a non-video asset.");
        return Complete(data, mime);

        VideoOperationCompletedResult Complete(string videoData, string mediaType) => new()
        {
            Videos = [new() { Type = "base64", Data = videoData, MediaType = mediaType }], ProviderMetadata = meta, Response = response
        };
    }

    private async Task<(JsonElement Raw, HeaderResponseData Response)> SendVideoAsync(HttpMethod method, string path, HttpContent? body,
        string model, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, method, path, body, "Bearer", key, headers, ct);
        // The status API can return either a small job envelope or the completed media as a data URL.
        var limit = method == HttpMethod.Get ? (NativeVideoMedia.InlineLimit + 2L) / 3 * 4 + 1024 * 1024 : 1024 * 1024;
        await response.Content.LoadIntoBufferAsync(limit, ct);
        return (await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), new HeaderResponseData
        {
            ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response)
                .Where(field => !field.Value.Contains(key, StringComparison.Ordinal)).ToDictionary()
        });
    }

    private static string VideoInput(VideoFile file) => NativeVideoMedia.Input(file, NativeVideoMedia.Family(file) ?? "image", allowInline: true);
    private static string? VideoUrl(JsonElement value) => String(value, "videoUrl") ?? String(value, "video_url") ?? String(value, "url");

    private static VideoJob ParseJob(string operation)
    {
        if (operation.Length <= 8192 && operation.StartsWith(OperationPrefix, StringComparison.Ordinal))
            try
            {
                if (JsonSerializer.Deserialize<VideoJob>(Base64Url.DecodeFromChars(operation.AsSpan(OperationPrefix.Length))) is
                    { Id.Length: > 0 and <= 256, Model.Length: > 0 } job) return job;
            }
            catch (Exception e) when (e is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid NanoGPT video operation.");
    }
}
