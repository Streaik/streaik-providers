using System.Buffers.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class FastInfraProvider
{
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt" };
    private static bool IsLtx(string model) => model is "lightricks/ltx-2.5" or "ltx-2.5" or "ltx-2.5-distilled" or "ltx-2-5-fast";
    internal static int PollSeconds(string model) => IsLtx(model) ? 2 : 5;

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(body, "model", request.Model);
        Set(body, "prompt", request.Prompt);
        if (request.Duration is { } duration && !body.ContainsKey("duration") && !body.ContainsKey("seconds")) Set(body, "seconds", duration);
        if (request.Resolution is { } size && !body.ContainsKey("resolution") && !body.ContainsKey("size")) Set(body, "size", size);
        if (request.AspectRatio is { } ratio && !body.ContainsKey("aspect_ratio")) Set(body, "aspect_ratio", ratio);
        if (request.Seed is { } seed && !body.ContainsKey("seed")) Set(body, "seed", seed);
        if (request.Image is { } image && !body.ContainsKey("image_url"))
        {
            var reference = image switch
            {
                VideoFileUrl { Url.Length: > 0 } url => url.Url,
                { Data.Length: > 0 } file => file.Data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    || file.Data.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? file.Data : $"data:{image.MediaType ?? "image/png"};base64,{file.Data}",
                _ => throw new ProviderRequestException("FastInfra video image data is required.")
            };
            Set(body, "image_url", reference);
        }
        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.GenerateAudio is not null) warnings.Add(new { type = "unsupported", feature = "generateAudio" });
        if (request.InputReferences?.Any() == true) warnings.Add(new { type = "unsupported", feature = "inputReferences" });
        if (request.FrameImages?.Any() == true) warnings.Add(new { type = "unsupported", feature = "frameImages" });

        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "videos", body, Bearer(key), headers, Json, ct);
        var operation = String(raw, "id");
        if (!ValidJobId(operation)) throw new JsonException("FastInfra did not return a valid video job ID.");
        return new() { Operation = operation!, Warnings = warnings, ProviderMetadata = JobMetadata(raw, key),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
                .Where(header => header.Value is not null).ToDictionary(header => header.Key, header => header.Value!) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidJobId(operation)) throw new ProviderRequestException("Invalid FastInfra video job ID.");
        using var client = CreateClient();
        var key = ApiKey();
        using var response = await SendAsync(client, HttpMethod.Get, "videos/" + Uri.EscapeDataString(operation), null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        VideoOperationStatusResult result = String(raw, "status") switch
        {
            "queued" or "in_progress" => new VideoOperationPendingResult(),
            "completed" => new VideoOperationCompletedResult { Videos = ReadVideos(raw) },
            "failed" => new VideoOperationErrorResult { Error = ProviderErrorText.Sanitize(String(raw, "error") ?? String(Property(raw, "error"), "message"), [key])
                ?? "FastInfra video generation failed." },
            _ => throw new JsonException("FastInfra returned an unknown video job status.")
        };
        result.ProviderMetadata = JobMetadata(raw, key);
        result.Response = new() { ModelId = String(raw, "model") ?? "", Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        return result;
    }

    private static List<VideoOperationVideoData> ReadVideos(JsonElement raw)
    {
        var videos = new List<VideoOperationVideoData>();
        foreach (var entry in Array(Property(raw, "data")))
        {
            if (String(entry, "b64_json") is not { Length: > 0 } data || !Base64.IsValid(data, out var length) || length == 0
                || String(entry, "format") is not (null or "mp4")) throw new JsonException("FastInfra returned invalid MP4 data.");
            videos.Add(new() { Type = "base64", Data = data, MediaType = "video/mp4" });
        }
        return videos.Count > 0 ? videos : throw new JsonException("FastInfra completed the job without a video.");
    }

    private static Dictionary<string, JsonElement> JobMetadata(JsonElement raw, string key)
    {
        var metadata = ToObject(raw);
        metadata.Remove("data"); // Media is delivered once, as the operation output.
        metadata.Remove("error"); // Failure details are returned through the sanitized error field.
        return Metadata(Id, SafeResult(JsonSerializer.SerializeToElement(metadata, Json), key));
    }

    private static bool ValidJobId(string? value) => value is { Length: > 0 and <= 256 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
