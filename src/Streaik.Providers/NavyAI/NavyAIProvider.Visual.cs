using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class NavyAIProvider
{
    private const string JobsPath = "images/generations";
    private const int ImageLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "partial_images", "n", "mask", "image", "images" };
    private sealed record Job(JsonElement Body, Dictionary<string, string> Headers, TimeSpan? RetryAfter);
    private sealed record Asset(string Value, bool IsInline, string? RevisedPrompt);
    private sealed record Media(string Data, string Mime);

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.Quality, request.Style, request.OutputFormat, request.ResponseFormat,
            request.Stream == true, request.N, false, [], request.AdditionalProperties, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var images = new List<string>();
        foreach (var image in request.Images ?? [])
            images.Add(image.ImageUrl ?? throw new ProviderRequestException("NavyAI requires image URLs or uploads rather than file IDs."));
        foreach (var file in request.ImageFiles ?? []) images.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
        if (images.Count == 0) throw new ProviderRequestException("NavyAI image editing requires at least one input image.");
        return await ImageAsync(request.Model, request.Prompt, request.Size, request.Quality, null, request.OutputFormat, null,
            request.Stream == true, request.N, request.Mask is not null || request.MaskFile is not null, images, request.AdditionalProperties, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), edit: true, ct);

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, string? quality, string? style,
        string? outputFormat, string? responseFormat, bool stream, int? count, bool mask, List<string> inputs,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("NavyAI requires an image prompt.");
        var payload = NativeMediaOptions.Read(Id, options, ImageControls, legacyMetadata: true);
        Set(payload, "model", model);
        Set(payload, "prompt", prompt);
        var explicitUrl = !stream && string.Equals(responseFormat ?? StringOption(payload, "response_format"), "url", StringComparison.OrdinalIgnoreCase);
        if (stream || responseFormat is not null) Set(payload, "response_format", explicitUrl ? "url" : "b64_json");
        else NativeVideoMedia.Default(payload, "response_format", "b64_json");
        NativeVideoMedia.Default(payload, "sync", true);
        if (size is not null) Set(payload, "size", size);
        if (quality is not null) Set(payload, "quality", quality);
        if (style is not null) Set(payload, "style", style);
        AddReferences(payload, inputs);

        var key = ApiKey();
        using var client = CreateClient();
        var job = await SendJobAsync(client, JobsPath, payload, key, headers, ct);
        if (!IsTerminal(job.Body) && JobId(job.Body) is { } id)
            job = await WaitForImageAsync(client, id, job, key, headers, ct);
        if (IsFailure(job.Body)) throw new ProviderRequestException(NativeVideoMedia.Failure(job.Body, key, "NavyAI image generation failed."), 502);

        var assets = ReadAssets(job.Body).ToArray();
        if (assets.Length == 0) throw new JsonException("NavyAI returned no image output.");
        using var delivery = CreateClient(Assets);
        var format = outputFormat ?? StringOption(payload, "output_format") ?? String(job.Body, "output_format") ?? "png";
        var images = new List<OpenAIImageData>();
        var bytesRemaining = ImageLimit;
        foreach (var asset in assets)
        {
            ct.ThrowIfCancellationRequested();
            var image = new OpenAIImageData { RevisedPrompt = ProviderErrorText.Sanitize(asset.RevisedPrompt, [key]) };
            if (explicitUrl && !asset.IsInline && !asset.Value.Contains(key, StringComparison.Ordinal))
            {
#pragma warning disable CS0618 // The OpenAI client explicitly requested URL output.
                image.Url = PublicMediaDelivery.RequirePublicHttpsUri(asset.Value).AbsoluteUri;
#pragma warning restore CS0618
            }
            else
            {
                var media = await ResolveAssetAsync(delivery, asset, $"image/{(format == "jpg" ? "jpeg" : format)}", bytesRemaining, key, ct);
                image.B64Json = media.Data;
                bytesRemaining -= DecodedLength(media.Data);
                format = media.Mime["image/".Length..];
            }
            images.Add(image);
        }

        var safe = SafeMediaResult(job.Body, key, assets.Select(asset => asset.Value));
        var usage = Property(safe, "usage");
        if (usage.ValueKind == JsonValueKind.Undefined) usage = Property(Property(safe, "result"), "usage");
        var result = new OpenAIImagesResponse
        {
            Created = Property(safe, "created") is { ValueKind: JsonValueKind.Number } created && created.TryGetInt64(out var seconds)
                ? seconds : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            OutputFormat = format, Size = size, Quality = quality, Data = images,
            Usage = usage.ValueKind == JsonValueKind.Object ? usage.Deserialize<OpenAIImageUsage>(Json) : null,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(Id, safe), Json) }
        };
        var warnings = new List<object>();
        if (count is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (mask) warnings.Add(new { type = "unsupported", feature = "mask" });
        if (inputs.Count > 5) warnings.Add(new { type = "unsupported", feature = "files" });
        if (warnings.Count != 0) result.AdditionalProperties["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        return ImageProviderUsage.Capture(result, safe, job.Headers, usage);
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ReadScoped(Id, request.ProviderOptions, NativeVideoMedia.Controls);
        Set(payload, "model", request.Model);
        if (request.Prompt is { } prompt) Set(payload, "prompt", prompt);
        Set(payload, "sync", false); // The video contract requires a pollable operation.
        if (request.AspectRatio is { } aspect) Set(payload, "aspect_ratio", aspect);
        if (request.Resolution is { } size) Set(payload, "size", size);
        if (request.Duration is { } duration) Set(payload, "seconds", duration);
        if (request.Seed is { } seed) Set(payload, "seed", seed);
        var inputs = new List<string>();
        if (request.Image is { } image) inputs.Add(NativeVideoMedia.Input(image, "image", allowInline: true));
        foreach (var reference in request.InputReferences ?? []) inputs.Add(NativeVideoMedia.Input(reference, NativeVideoMedia.Family(reference) ?? "image", allowInline: true));
        foreach (var frame in request.FrameImages ?? []) inputs.Add(NativeVideoMedia.Input(frame.Image, "image", allowInline: true));
        AddReferences(payload, inputs);
        using var client = CreateClient();
        var key = ApiKey();
        var job = await SendJobAsync(client, JobsPath, payload, key, headers, ct);
        if (IsFailure(job.Body)) throw new ProviderRequestException(NativeVideoMedia.Failure(job.Body, key, "NavyAI video submission failed."), 502);
        var id = JobId(job.Body);
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("NavyAI returned an invalid video job ID.");
        var warnings = new List<object>();
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.GenerateAudio is not null) warnings.Add(new { type = "unsupported", feature = "generateAudio" });
        if (inputs.Count > 5) warnings.Add(new { type = "unsupported", feature = "inputReferences" });
        return new() { Operation = id!, Warnings = warnings, ProviderMetadata = JobMetadata(job, key),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = job.Headers } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        var job = await SendJobAsync(client, JobPath(operation), null, key, headers, ct);
        VideoOperationStatusResult result;
        if (IsFailure(job.Body)) result = new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(job.Body, key, "NavyAI video generation failed.") };
        else if (!IsTerminal(job.Body)) result = new VideoOperationPendingResult();
        else
        {
            using var delivery = CreateClient(Assets);
            var videos = new List<VideoOperationVideoData>();
            var remaining = NativeVideoMedia.InlineLimit;
            foreach (var asset in ReadAssets(job.Body))
            {
                var media = await ResolveAssetAsync(delivery, asset, "video/mp4", remaining, key, ct);
                remaining -= DecodedLength(media.Data);
                videos.Add(new() { Type = "base64", MediaType = media.Mime, Data = media.Data });
            }
            result = videos.Count > 0 ? new VideoOperationCompletedResult { Videos = videos }
                : new VideoOperationErrorResult { Error = "NavyAI completed the job without video output." };
        }
        result.ProviderMetadata = JobMetadata(job, key);
        result.Response = new() { Timestamp = DateTime.UtcNow, Headers = job.Headers, ModelId = String(job.Body, "model") ?? "" };
        return result;
    }

    private static async Task<Job> SendJobAsync(HttpClient client, string path, Dictionary<string, JsonElement>? payload,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var request = payload is null ? new HttpRequestMessage(HttpMethod.Get, path) : NativeHttp.Post(path, payload, Bearer(key), headers, Json, "application/json");
        if (payload is null) { Bearer(key)(request.Headers); NativeHttp.ApplyHeaders(request, headers); }
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return new(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), SafeHeaders(response, key),
            response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow);
    }

    private static async Task<Job> WaitForImageAsync(HttpClient client, string id, Job job, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var path = JobPath(id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            while (!IsTerminal(job.Body))
            {
                var delay = Math.Clamp(job.RetryAfter?.TotalMilliseconds ?? 2000, 100, 30_000);
                await Task.Delay(TimeSpan.FromMilliseconds(delay), deadline.Token);
                job = await SendJobAsync(client, path, null, key, headers, deadline.Token);
            }
            return job;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("NavyAI image generation timed out.", 504);
        }
    }

    private static string JobPath(string id) => NativeVideoMedia.ValidId(id) ? $"{JobsPath}/{Uri.EscapeDataString(id)}"
        : throw new ProviderRequestException("Invalid NavyAI job ID.", 422);

    private static string? JobId(JsonElement body) => String(body, "id") ?? String(body, "job_id") ?? String(body, "task_id");
    private static string? Status(JsonElement body) => (String(body, "status") ?? String(body, "state"))?.Trim().ToLowerInvariant();
    private static bool IsFailure(JsonElement body) => Status(body) is "failed" or "error" or "cancelled" or "canceled";
    private static bool IsTerminal(JsonElement body) => IsFailure(body) || Status(body) is "completed" or "complete" or "succeeded" or "success" or "done"
        || ReadAssets(body).Any();

    private static IEnumerable<Asset> ReadAssets(JsonElement body)
    {
        var data = Property(body, "data");
        if (data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            var result = Property(body, "result");
            data = Property(result, "data");
            if (data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) data = result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? body : result;
        }
        IEnumerable<JsonElement> items = data.ValueKind == JsonValueKind.Array ? Array(data) : [data];
        foreach (var item in items)
        {
            if ((String(item, "b64_json") ?? String(item, "base64")) is { Length: > 0 } inline) yield return new(inline, true, String(item, "revised_prompt"));
            else if ((item.ValueKind == JsonValueKind.String ? item.GetString() : String(item, "url") ?? String(item, "video_url") ?? String(item, "output_url")) is { Length: > 0 } url)
                yield return new(url, url.StartsWith("data:", StringComparison.OrdinalIgnoreCase), String(item, "revised_prompt"));
        }
    }

    private static async Task<Media> ResolveAssetAsync(HttpClient client, Asset asset, string fallback, int limit, string key, CancellationToken ct)
    {
        if (limit <= 0) throw new ProviderRequestException("NavyAI output exceeds the inline size limit.", 413);
        var family = fallback[..fallback.IndexOf('/')];
        if (asset.IsInline)
        {
            var encoded = StripDataUrl(asset.Value, family, out var mime);
            return new(Convert.ToBase64String(DecodeInline(encoded, limit)), mime ?? fallback);
        }
        if (asset.Value.Contains(key, StringComparison.Ordinal)) throw new JsonException("NavyAI returned an unsafe media URL.");
        if (family == "video" && PublicMediaDelivery.RequirePublicHttpsUri(asset.Value).AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
            fallback = "video/webm";
        var (data, contentType) = await PublicMediaDelivery.DownloadAsync(client, asset.Value, fallback, limit, ct);
        if (data.Length == 0 || !contentType.StartsWith(family + "/", StringComparison.OrdinalIgnoreCase))
            throw new JsonException($"NavyAI returned invalid {family} output.");
        return new(data, contentType);
    }

    private static string StripDataUrl(string value, string family, out string? mime)
    {
        mime = null;
        if (!value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return value;
        var comma = value.IndexOf(',');
        if (comma < 6 || !value.AsSpan(5, comma - 5).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            throw new JsonException("NavyAI returned an invalid media data URL.");
        mime = value[5..(comma - 7)];
        if (!mime.StartsWith(family + "/", StringComparison.OrdinalIgnoreCase)
            || !mime.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '/' or '.' or '+' or '-'))
            throw new JsonException("NavyAI returned an unexpected media type.");
        return value[(comma + 1)..];
    }

    private static int DecodedLength(string encoded) => encoded.Length / 4 * 3 - (encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0);

    private static byte[] DecodeInline(string encoded, int limit)
    {
        if (DecodedLength(encoded) > limit) throw new ProviderRequestException("NavyAI output exceeds the inline size limit.", 413);
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            return bytes.Length > 0 ? bytes : throw new JsonException("NavyAI returned empty media output.");
        }
        catch (FormatException) { throw new JsonException("NavyAI returned invalid base64 media."); }
    }

    private static void AddReferences(Dictionary<string, JsonElement> payload, List<string> inputs)
    {
        if (inputs.Count == 1) Set(payload, "image_url", inputs[0]);
        else if (inputs.Count > 1) Set(payload, "image_url", inputs.Take(5).ToArray());
    }

    private static Dictionary<string, JsonElement> JobMetadata(Job job, string key)
        => Metadata(Id, SafeMediaResult(job.Body, key, ReadAssets(job.Body).Select(asset => asset.Value)));

    private static Dictionary<string, string> SafeHeaders(HttpResponseMessage response, string key)
        => NativeHttp.SafeResponseMetadataHeaders(response).Where(h => !h.Value.Contains(key, StringComparison.Ordinal)).ToDictionary();
}
