using System.Buffers.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.MumeAI;

internal sealed partial class MumeAIProvider
{
    private static readonly HashSet<string> VideoControls = new(NativeVideoMedia.Controls, StringComparer.OrdinalIgnoreCase)
        { "prompt", "operation", "id", "image" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("MumeAI video generation requires a prompt.");
        var fields = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(fields, "model", request.Model);
        Set(fields, "prompt", request.Prompt);
        if (request.AspectRatio is { } aspectRatio) Set(fields, "aspect_ratio", aspectRatio);
        if (request.Resolution is { } resolution) Set(fields, "resolution", resolution);
        if (request.Duration is { } duration) Set(fields, "duration", duration);
        if (request.Seed is { } seed) Set(fields, "seed", seed);
        if (request.Fps is { } fps) Set(fields, "fps", fps);
        if (request.GenerateAudio is { } generateAudio) Set(fields, "generate_audio", generateAudio);
        var frames = (request.FrameImages ?? []).Select(frame => Frame(frame.Image, frame.FrameType)).ToList();
        if (request.Image is { } image) frames.Insert(0, Frame(image, "first_frame"));
        if (frames.Count > 0) Set(fields, "frame_images", frames);

        var key = ApiKey();
        using var client = CreateClient();
        using var outbound = NativeHttp.Post("videos", fields, Bearer(key), headers, Json, "application/json");
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var id = String(raw, "id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("MumeAI did not return a valid video job ID.");
        return new()
        {
            Operation = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id!, request.Model), Json)),
            Warnings = request.N is > 1 ? [new { type = "unsupported", feature = "n" }] : [],
            ProviderMetadata = VideoMetadata(raw, key), Response = VideoResponse(request.Model, upstream)
        };

        static object Frame(VideoFile image, string frameType) => new
        {
            type = "image_url", image_url = new { url = NativeVideoMedia.Input(image, "image", allowInline: true) }, frame_type = frameType
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ParseJob(operation);
        var key = ApiKey();
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Get, $"videos/{Uri.EscapeDataString(job.Id)}");
        Bearer(key)(outbound.Headers);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var url = String(raw, "url");
        var status = String(raw, "status")?.Trim().ToLowerInvariant();
        var response = VideoResponse(job.Model, upstream);
        var metadata = VideoMetadata(raw, key);
        if (status is "failed" or "error" or "canceled" or "cancelled" or "expired")
            return new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(raw, key, $"MumeAI video job {status}."), ProviderMetadata = metadata, Response = response };
        if (status != "completed") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (string.IsNullOrWhiteSpace(url))
            return new VideoOperationErrorResult { Error = "MumeAI completed without a video URL.", ProviderMetadata = metadata, Response = response };

        using var assets = CreateClient(Assets);
        var result = await NativeVideoMedia.DownloadAsync(assets, url, null, ct);
        result.ProviderMetadata = metadata;
        result.Response = response;
        return result;
    }

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement raw, string key)
        => Metadata(Id, SafeMediaResult(raw, key, String(raw, "url") is { } url ? [url] : []));

    private static HeaderResponseData VideoResponse(string model, HttpResponseMessage response)
        => new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };

    private static VideoJob ParseJob(string operation)
    {
        if (operation.Length <= 4096)
            try
            {
                if (JsonSerializer.Deserialize<VideoJob>(Base64Url.DecodeFromChars(operation), Json) is { } job
                    && NativeVideoMedia.ValidId(job.Id) && job.Model is { Length: > 0 and <= 512 } && !job.Model.Any(char.IsControl)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid MumeAI video operation.");
    }

    private sealed record VideoJob(string Id, string Model);
}
