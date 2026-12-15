using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers;

internal sealed partial class ZenlayerProvider : IVideoProvider
{
    private const string ViduTasks = "v1/vidu/tasks/", SeedanceTasks = "v1/contents/generations/tasks", VeoPath = "v1/v1beta/";
    private static readonly HashSet<string> VideoReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "content", "instances", "stream", "n", "inputReferences", "frameImages" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var family = FamilyFor(request.Model);
        if (string.IsNullOrWhiteSpace(request.Prompt) || family is null)
            throw new ProviderRequestException("Zenlayer requires a prompt and a Vidu, Seedance, or Veo model.", 422);
        var fields = ReadScoped(Id, request.ProviderOptions, VideoReserved);
        var path = family switch
        {
            "vidu" => Vidu(request, fields),
            "seedance" => Seedance(request, fields),
            _ => Veo(request, fields)
        };
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, path, fields, VideoAuth(family, key), headers, Json, ct);
        var job = new VideoJob(family, String(raw, family switch { "vidu" => "task_id", "veo" => "name", _ => "id" }) ?? "", request.Model);
        if (!ValidJob(job)) throw new JsonException("Zenlayer returned an invalid video operation.");
        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        return new() { Operation = "zlv1_" + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(job, Json)),
            ProviderMetadata = Metadata(Id, SafeResult(raw, key)), Warnings = warnings, Response = VideoInfo(job, NativeHttp.SafeResponseMetadataHeaders(upstream)
                .Where(header => header.Value is not null).ToDictionary(header => header.Key, header => header.Value!)) };
    }

    private static string Vidu(VideoRequest request, Dictionary<string, JsonElement> fields)
    {
        if (request.InputReferences?.Any() == true) throw new ProviderRequestException("Use a first or last frame for Zenlayer Vidu video.", 422);
        Set(fields, "model", request.Model);
        Set(fields, "prompt", request.Prompt);
        Put(fields, "duration", request.Duration);
        Put(fields, "seed", request.Seed);
        Put(fields, "resolution", request.Resolution);
        Put(fields, "aspect_ratio", request.AspectRatio);
        Put(fields, "audio", request.GenerateAudio);
        var frames = request.FrameImages?.ToArray() ?? [];
        if (frames.Length > 2) throw new ProviderRequestException("Vidu supports up to two frame images.", 422);
        if (frames.Length == 2)
        {
            Set(fields, "images", frames.OrderBy(frame => IsLast(frame)).Select(frame => Input(frame.Image, "image", true)).ToArray());
            return "v1/vidu/start-end2video";
        }
        if ((request.Image ?? frames.FirstOrDefault()?.Image) is { } image)
        {
            Set(fields, "images", new[] { Input(image, "image", true) });
            return "v1/vidu/img2video";
        }
        if (fields.TryGetValue("images", out var native) && native.ValueKind == JsonValueKind.Array && native.GetArrayLength() is 1 or 2)
            return native.GetArrayLength() == 1 ? "v1/vidu/img2video" : "v1/vidu/start-end2video";
        Default(fields, "style", "general");
        return "v1/vidu/text2video";
    }

    private static string Seedance(VideoRequest request, Dictionary<string, JsonElement> fields)
    {
        var content = new List<object> { new { type = "text", text = request.Prompt } };
        foreach (var frame in request.FrameImages ?? []) content.Add(Reference(frame.Image, "image", frame.FrameType));
        if (request.Image is { } image) content.Add(Reference(image, "image", "first_frame"));
        foreach (var input in request.InputReferences ?? [])
        {
            var kind = Family(input) ?? "image";
            if (kind is not ("image" or "audio" or "video")) throw new ProviderRequestException("Unsupported Seedance reference type.", 422);
            content.Add(Reference(input, kind, "reference_" + kind));
        }
        Set(fields, "model", request.Model);
        Set(fields, "content", content);
        Put(fields, "resolution", request.Resolution);
        Put(fields, "ratio", request.AspectRatio);
        Put(fields, "duration", request.Duration);
        Put(fields, "seed", request.Seed);
        Put(fields, "generate_audio", request.GenerateAudio);
        return SeedanceTasks;

        static object Reference(VideoFile file, string kind, string role)
        {
            var type = kind + "_url";
            return new Dictionary<string, object> { ["type"] = type, [type] = new { url = Input(file, kind, true) }, ["role"] = role };
        }
    }

    private static string Veo(VideoRequest request, Dictionary<string, JsonElement> fields)
    {
        if (!ValidId(request.Model)) throw new ProviderRequestException("Invalid Zenlayer Veo model.");
        var instance = new Dictionary<string, object> { ["prompt"] = request.Prompt };
        var frames = request.FrameImages?.ToArray() ?? [];
        if ((request.Image ?? frames.FirstOrDefault(frame => !IsLast(frame))?.Image) is { } image) instance["image"] = VeoImage(image);
        if (frames.FirstOrDefault(IsLast)?.Image is { } last) instance["lastFrame"] = VeoImage(last);
        if (request.InputReferences?.Any() == true)
            instance["referenceImages"] = request.InputReferences.Select(reference => new { image = VeoImage(reference), referenceType = "asset" }).ToArray();
        var parameters = TakeObject(fields, "parameters");
        Put(parameters, "durationSeconds", request.Duration);
        Put(parameters, "aspectRatio", request.AspectRatio);
        Put(parameters, "resolution", request.Resolution);
        Put(parameters, "seed", request.Seed);
        Put(parameters, "generateAudio", request.GenerateAudio);
        Set(fields, "instances", new[] { instance });
        Set(fields, "parameters", parameters);
        return VeoPath + $"models/{request.Model}:predictLongRunning";

        static object VeoImage(VideoFile media)
        {
            var data = Input(media, "image", true);
            if (!data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("Veo requires inline frame images.", 422);
            var image = EmbeddedAttachment.FromDataUrl(data, "frame");
            return new { bytesBase64Encoded = Convert.ToBase64String(image.Bytes), mimeType = image.MediaType };
        }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = DecodeJob(operation);
        var path = job.Family switch { "vidu" => $"{ViduTasks}{job.Id}/creations", "seedance" => $"{SeedanceTasks}/{job.Id}", _ => VeoPath + job.Id };
        using var client = CreateClient();
        var key = ApiKey();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        VideoAuth(job.Family, key)(request.Headers);
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);

        var state = String(raw, job.Family == "vidu" ? "state" : "status")?.ToLowerInvariant();
        var failed = state is "failed" or "fail" or "error" or "cancelled" or "canceled" or "expired"
            || job.Family == "veo" && Property(raw, "error").ValueKind == JsonValueKind.Object;
        var done = state is "succeeded" or "success" || job.Family == "veo" && Property(raw, "done").ValueKind == JsonValueKind.True;
        var urls = done && !failed ? VideoUrls(job.Family, raw).OfType<string>().Where(url => url.Length > 0).ToArray() : [];
        VideoOperationStatusResult result;
        if (failed)
            result = new VideoOperationErrorResult { Error = Failure(raw, key, $"Zenlayer {job.Family} video generation failed.") };
        else if (!done)
            result = new VideoOperationPendingResult();
        else if (urls.Length == 0)
            result = new VideoOperationErrorResult { Error = "Zenlayer completed the operation without delivering a video." };
        else
        {
            using var delivery = CreateClient(Id + "-assets");
            var remaining = InlineLimit;
            var videos = new List<VideoOperationVideoData>();
            foreach (var url in urls)
            {
                var (data, mime) = await VideoAssetAsync(delivery, url, job.Family, key, remaining, ct);
                remaining -= data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
                videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
            }
            result = new VideoOperationCompletedResult { Videos = videos };
        }
        result.ProviderMetadata = Metadata(Id, SafeMediaResult(raw, key, urls));
        result.Response = VideoInfo(job, NativeHttp.SafeResponseMetadataHeaders(response));
        return result;
    }

    private async Task<(string Data, string Mime)> VideoAssetAsync(HttpClient delivery, string url, string family, string key, int limit, CancellationToken ct)
    {
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
        // Only Zenlayer's own Veo file endpoint may receive its API key. CDN delivery never inherits request headers.
        if (family != "veo" || !uri.IdnHost.Equals("gateway.theturbo.ai", StringComparison.OrdinalIgnoreCase)
            || !uri.AbsolutePath.StartsWith("/v1/", StringComparison.Ordinal))
            return await PublicMediaDelivery.DownloadAsync(delivery, url, "video/mp4", limit, ct);
        using var outbound = new HttpRequestMessage(HttpMethod.Get, uri);
        VideoAuth(family, key)(outbound.Headers);
        using var client = CreateClient();
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream") mime = "video/mp4";
        if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected Veo asset type.");
        if (response.Content.Headers.ContentLength > limit) throw new ProviderRequestException("Video exceeds the inline size limit.", 413);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return (await BoundedBase64Async(stream, limit, ct), mime);
    }

    private static IEnumerable<string?> VideoUrls(string family, JsonElement body) => family switch
    {
        "vidu" => Array(Property(body, "creations")).Select(item => String(item, "url")),
        "seedance" => [String(Property(body, "content"), "video_url")],
        _ => Array(Property(Property(Property(body, "response"), "generateVideoResponse"), "generatedSamples"))
            .Select(item => String(Property(item, "video"), "uri"))
    };

    private static HeaderResponseData VideoInfo(VideoJob job, Dictionary<string, string> headers)
        => new() { ModelId = job.Model, Timestamp = DateTime.UtcNow, Headers = headers };

    private static Action<HttpRequestHeaders> VideoAuth(string family, string key)
        => family == "veo" ? h => h.Add("x-goog-api-key", key) : Bearer(key);
    private static void Put<T>(Dictionary<string, JsonElement> fields, string name, T value) { if (value is not null) Set(fields, name, value); }
    private static bool IsLast(VideoFrameImage frame) => frame.FrameType?.Contains("last", StringComparison.OrdinalIgnoreCase) == true;
    private static string? FamilyFor(string? model) => model is null ? null : model.StartsWith("vidu", StringComparison.OrdinalIgnoreCase) ? "vidu"
        : model.Contains("seedance", StringComparison.OrdinalIgnoreCase) ? "seedance" : model.StartsWith("veo", StringComparison.OrdinalIgnoreCase) ? "veo" : null;

    private static bool ValidJob(VideoJob job) => job.Model is { Length: > 0 and <= 256 } && FamilyFor(job.Model) == job.Family && job.Id is not null
        && (job.Family != "veo" ? ValidId(job.Id) : job.Id.Split('/') switch
        {
            ["models", var model, "operations", var id] => model == job.Model && ValidId(model) && ValidId(id),
            ["operations", var id] => ValidId(id),
            _ => false
        });

    private static VideoJob DecodeJob(string operation)
    {
        if (operation is { Length: <= 2048 } && operation.StartsWith("zlv1_", StringComparison.Ordinal))
        {
            try
            {
                if (JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(operation[5..]), Json) is { } job && ValidJob(job)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        }
        throw new ProviderRequestException("Invalid Zenlayer video operation.");
    }

    private sealed record VideoJob(string Family, string Id, string Model);
}
