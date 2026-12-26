using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.HiNow;

internal sealed partial class HiNowProvider
{
    private const int ImageLimit = 32 * 1024 * 1024;
    private const int AudioLimit = 32 * 1024 * 1024;
    private const string VideoTokenPrefix = "hnv1_";
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "async", "stream", "n", "size", "mask", "response_format", "partial_images" };
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "async", "stream" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, [], headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("HiNow supports reference images, not masks.", 422);
        var images = new List<string>();
        foreach (var file in request.ImageFiles ?? []) images.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
        foreach (var image in request.Images ?? [])
        {
            if (image.ImageUrl is not { Length: > 0 } url) throw new ProviderRequestException("HiNow needs an image URL or upload.", 422);
            images.Add(url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ? url : PublicMediaDelivery.RequirePublicHttpsUri(url).AbsoluteUri);
        }
        if (images.Count == 0) throw new ProviderRequestException("HiNow image editing requires a reference image.", 422);
        return await ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, images, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data!) yield return CompletedImage(result, false, image.B64Json!);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var image in result.Data!) yield return CompletedImage(result, true, image.B64Json!);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string? prompt, string? size, int? count,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyList<string> images, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("HiNow requires an image prompt.");
        if (count is not (null or 1)) throw new ProviderRequestException("HiNow generates one image per request.", 422);
        var body = Read(Id, options, ImageControls, legacyMetadata: true);
        Set(body, "model", model);
        Set(body, "prompt", prompt);
        Set(body, "async", false);
        if (images.Count > 0) Set(body, "images", images);
        var parameters = body.GetValueOrDefault("parameters");
        if (parameters.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            throw new ProviderRequestException("HiNow image parameters must be an object.");
        var aspect = StringOption(body, "aspectRatio");
        body.Remove("aspectRatio");
        var ratio = aspect ?? size switch
        {
            "1024x1024" => "1:1", "1536x1024" => "3:2", "1024x1536" => "2:3", _ => null
        };
        if (ratio is not null && Property(parameters, "aspect_ratio").ValueKind == JsonValueKind.Undefined)
        {
            var fields = parameters.ValueKind == JsonValueKind.Object ? parameters.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : [];
            Set(fields, "aspect_ratio", ratio);
            Set(body, "parameters", fields);
        }

        using var client = CreateClient();
        var key = ApiKey();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "images", body, Bearer(key), headers, Json, ct);
        var urls = OutputUrls(Data(raw));
        var outputs = await AssetsAsync(urls, "image", "image/jpeg", ImageLimit, ct);
        return new()
        {
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Size = size,
            OutputFormat = outputs.Select(x => x.Mime).Distinct().Count() == 1 ? ImageFormat(outputs[0].Mime) : null,
            Data = outputs.Select(x => new OpenAIImageData { B64Json = x.Data }).ToList(),
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(Id, SafeMediaResult(raw, key, urls)), Json) }
        };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(body, "model", request.Model);
        Set(body, "prompt", request.Prompt);
        Set(body, "async", true);
        if (request.Duration is { } duration) Set(body, "duration", duration);
        var frames = request.FrameImages?.ToArray() ?? [];
        if (frames.Length > 2) throw new ProviderRequestException("HiNow accepts at most two keyframes.", 422);
        var images = frames.Length > 0
            ? frames.OrderBy(frame => frame.FrameType.Contains("last", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .Select(frame => NativeVideoMedia.Input(frame.Image, "image", true)).ToList()
            : (request.Image is { } image ? new List<string> { NativeVideoMedia.Input(image, "image", true) } : [])
                .Concat((request.InputReferences ?? []).Select(image => NativeVideoMedia.Input(image, "image", true))).ToList();
        if (images.Count > 0) Set(body, "images", images);
        if (string.IsNullOrWhiteSpace(request.Prompt) && !body.ContainsKey("images"))
            throw new ProviderRequestException("HiNow video needs a prompt or reference image.");

        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "videos", body, Bearer(key), headers, Json, ct);
        var data = Data(raw);
        var id = String(data, "job_id") ?? String(data, "id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("HiNow did not return a valid video job ID.");
        var metadata = SafeMediaResult(raw, key, VideoUrls(data));
        return new()
        {
            Operation = VideoTokenPrefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id!, request.Model), Json)),
            ProviderMetadata = Metadata(Id, metadata), Response = VideoInfo(request.Model, SafeHeaders(upstream)),
            Warnings = VideoWarnings(request)
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ParseVideoJob(operation);
        using var client = CreateClient();
        var key = ApiKey();
        using var message = new HttpRequestMessage(HttpMethod.Get, $"media/jobs/{job.JobId}");
        Bearer(key)(message.Headers);
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var data = Data(raw);
        var result = Property(data, "result");
        var urls = OutputUrls(result.ValueKind == JsonValueKind.Undefined ? data : result);
        var metadata = Metadata(Id, SafeMediaResult(raw, key, VideoUrls(data)));
        var info = VideoInfo(job.Model, NativeHttp.SafeResponseMetadataHeaders(response));
        switch (String(data, "status")?.ToLowerInvariant())
        {
            case "queued" or "running" or "pending" or "processing":
                return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = info };
            case "succeeded" or "success" or "completed" when urls.Length > 0:
                var media = await AssetsAsync(urls, "video", "video/mp4", NativeVideoMedia.InlineLimit, ct);
                return new VideoOperationCompletedResult { ProviderMetadata = metadata, Response = info,
                    Videos = media.Select(x => new VideoOperationVideoData { Type = "base64", Data = x.Data, MediaType = x.Mime }).ToArray() };
            case "succeeded" or "success" or "completed":
                return new VideoOperationErrorResult { ProviderMetadata = metadata, Response = info, Error = "HiNow completed without a video." };
            default:
                return new VideoOperationErrorResult { ProviderMetadata = metadata, Response = info,
                    Error = NativeVideoMedia.Failure(Data(metadata[Id]), key, "HiNow video generation failed or returned an unknown status.") };
        }
    }

    private static HeaderResponseData VideoInfo(string model, Dictionary<string, string> headers)
        => new() { ModelId = model, Headers = headers, Timestamp = DateTime.UtcNow };

    private static Dictionary<string, string> SafeHeaders(Dictionary<string, string?> headers)
        => NativeHttp.SafeResponseMetadataHeaders(headers).Where(p => p.Value is not null)
            .ToDictionary(p => p.Key, p => p.Value!, StringComparer.OrdinalIgnoreCase);

    private static List<object> VideoWarnings(VideoRequest request)
    {
        var warnings = new List<object>();
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.Seed is not null) warnings.Add(new { type = "unsupported", feature = "seed" });
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.GenerateAudio is not null) warnings.Add(new { type = "unsupported", feature = "generateAudio" });
        if (request.Resolution is not null) warnings.Add(new { type = "unsupported", feature = "resolution" });
        if (request.AspectRatio is not null) warnings.Add(new { type = "unsupported", feature = "aspectRatio" });
        return warnings;
    }

    private static VideoJob ParseVideoJob(string value)
    {
        if (value.Length <= 2048 && value.StartsWith(VideoTokenPrefix, StringComparison.Ordinal))
            try
            {
                var job = JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(value[VideoTokenPrefix.Length..]), Json);
                if (job is not null && NativeVideoMedia.ValidId(job.JobId) && !string.IsNullOrWhiteSpace(job.Model)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid HiNow video operation.");
    }

    private static JsonElement Data(JsonElement body) => Property(body, "data") is { ValueKind: JsonValueKind.Object } data ? data : body;

    private static string[] OutputUrls(JsonElement data)
        => Array(Property(data, "urls")).Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString())
            .Concat(new[] { String(data, "url"), String(data, "audio_url"), String(data, "video_url"), String(data, "image_url") })
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct(StringComparer.Ordinal).ToArray();

    private static IEnumerable<string> VideoUrls(JsonElement data) => OutputUrls(data).Concat(OutputUrls(Property(data, "result")));

    private async Task<List<(string Data, string Mime)>> AssetsAsync(string[] urls, string kind, string fallback, int limit, CancellationToken ct)
    {
        if (urls.Length is 0 or > 32) throw new JsonException("HiNow returned an invalid number of media outputs.");
        using var delivery = CreateClient(Assets);
        var assets = new List<(string, string)>();
        foreach (var url in urls)
        {
            if (limit <= 0) throw new IOException("HiNow media exceeds the inline size limit.");
            var (encoded, mime) = url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                ? InlineAsset(url, fallback, limit)
                : await PublicMediaDelivery.DownloadAsync(delivery, url, FallbackMime(url, fallback), limit, ct);
            if (!mime.StartsWith(kind + "/", StringComparison.OrdinalIgnoreCase) || !Base64.IsValid(encoded, out var length) || length == 0 || length > limit)
                throw new JsonException("HiNow returned invalid media.");
            limit -= length;
            assets.Add((encoded, mime));
        }
        return assets;
    }

    private static (string Data, string Mime) InlineAsset(string url, string fallback, int limit)
    {
        var comma = url.IndexOf(',');
        if (comma is < 12 or > 127 || !url.AsSpan(5, comma - 5).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
            || url.Length - comma - 1 > (limit + 2L) / 3 * 4)
            throw new JsonException("Invalid HiNow media data URL.");
        var mime = url[5..(comma - 7)];
        return (url[(comma + 1)..], mime.Length == 0 ? fallback : mime);
    }

    private static string ImageFormat(string mime) => mime == "image/jpeg" ? "jpeg" : mime[6..];

    private static string FallbackMime(string url, string fallback)
        => Path.GetExtension(PublicMediaDelivery.RequirePublicHttpsUri(url).AbsolutePath).ToLowerInvariant() switch
        {
            ".png" => "image/png", ".webp" => "image/webp", ".jpg" or ".jpeg" => "image/jpeg",
            ".wav" => "audio/wav", ".mp3" => "audio/mpeg", ".ogg" => "audio/ogg", ".flac" => "audio/flac",
            ".webm" => "video/webm", ".mp4" => "video/mp4", _ => fallback
        };

    private sealed record VideoJob(string JobId, string Model);
}
