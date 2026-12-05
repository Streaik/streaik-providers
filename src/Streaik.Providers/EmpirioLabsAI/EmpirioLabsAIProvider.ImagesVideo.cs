using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EmpirioLabsAI;

internal sealed partial class EmpirioLabsAIProvider : IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "sync", "response_format", "num_images", "n", "resolution", "size", "stream", "partial_images", "image", "images", "mask" };
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "resolution", "aspect_ratio", "aspectRatio", "duration", "generate_audio", "generateAudio", "image",
        "image_url", "images", "reference_images", "inputReferences", "frameImages", "stream"
    };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImagePayload(request.AdditionalProperties, request.Model, request.Prompt, request.N, request.Size);
        Optional(payload, "background", request.Background);
        Optional(payload, "moderation", request.Moderation);
        Optional(payload, "output_format", request.OutputFormat);
        Optional(payload, "quality", request.Quality);
        Optional(payload, "style", request.Style);
        Optional(payload, "user", request.User);
        return RunImageAsync(payload, request.OutputFormat, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImagePayload(request.AdditionalProperties, request.Model, request.Prompt, request.N, request.Size);
        Optional(payload, "background", request.Background);
        Optional(payload, "input_fidelity", request.InputFidelity);
        Optional(payload, "moderation", request.Moderation);
        Optional(payload, "output_format", request.OutputFormat);
        Optional(payload, "quality", request.Quality);
        Optional(payload, "user", request.User);
        var inputs = new List<string>();
        foreach (var input in request.Images ?? []) inputs.Add(ImageRef(input.ImageUrl));
        foreach (var file in request.ImageFiles ?? []) inputs.Add(await InlineImageAsync(file, ct));
        if (inputs.Count == 0) throw new ProviderRequestException("EmpirioLabsAI edits require an image.");
        Set(payload, "image", inputs);
        if (request.MaskFile is { } mask) Set(payload, "mask", await InlineImageAsync(mask, ct));
        else if (request.Mask is not null) Set(payload, "mask", ImageRef(request.Mask.ImageUrl));
        return await RunImageAsync(payload, request.OutputFormat, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var completed in ImageEvents(result, false)) yield return completed;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var completed in ImageEvents(result, true)) yield return completed;
    }

    private static IEnumerable<JsonElement> ImageEvents(OpenAIImagesResponse result, bool edit)
        => (result.Data ?? []).Select(image => NativeMediaOptions.CompletedImage(new() { Data = [image], Created = result.Created, Usage = result.Usage,
            OutputFormat = result.OutputFormat, Background = result.Background, Quality = result.Quality, Size = result.Size,
            AdditionalProperties = result.AdditionalProperties }, edit));

    private static Dictionary<string, JsonElement> ImagePayload(Dictionary<string, JsonElement>? options, string? model, string? prompt, int? count, string? size)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("EmpirioLabsAI images require a prompt.");
        var payload = NativeMediaOptions.Read(Id, options, ImageFields);
        Set(payload, "model", model);
        Set(payload, "prompt", prompt);
        Set(payload, "sync", true);
        Set(payload, "response_format", "b64_json");
        Optional(payload, "num_images", count);
        Optional(payload, "resolution", size);
        return payload;
    }

    private async Task<OpenAIImagesResponse> RunImageAsync(Dictionary<string, JsonElement> payload, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await CompleteJobAsync(await PostAsync("images/generations", payload, headers, ct), headers, ct);
        var assets = new List<OpenAIImageData>();
        var remaining = ImageLimit;
        var mime = format?.ToLowerInvariant() switch { "jpeg" or "jpg" => "image/jpeg", "webp" => "image/webp", _ => "image/png" };
        var root = PayloadRoot(result.Body);
        using var delivery = CreateClient(Assets);
        foreach (var source in root.Equals(result.Body) ? new[] { root } : new[] { result.Body, root })
            foreach (var item in new[] { "data", "images", "output" }.SelectMany(field => Array(Property(source, field))))
            {
                var url = item.ValueKind == JsonValueKind.String ? item.GetString() : String(item, "url");
                var value = String(item, "b64_json") ?? url;
                if (string.IsNullOrWhiteSpace(value)) continue;
                var (data, type, size) = await OutputAsync(delivery, value, mime, remaining, ct);
                mime = type;
                remaining -= size;
                assets.Add(new() { B64Json = data, RevisedPrompt = String(item, "revised_prompt") });
            }
        if (assets.Count == 0) throw new JsonException("EmpirioLabsAI returned no images.");
        var usage = Property(result.Body, "usage");
        if (usage.ValueKind == JsonValueKind.Undefined) usage = Property(root, "usage");
        var extras = NativeMediaOptions.Metadata("providerMetadata", NativeMediaOptions.Metadata(Id, SafeMedia(result.Body)));
        return new() { Created = Long(result.Body, "created") ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = assets,
            OutputFormat = mime switch { "image/jpeg" => "jpeg", "image/webp" => "webp", _ => "png" }, AdditionalProperties = extras,
            Usage = usage.ValueKind == JsonValueKind.Object ? usage.Deserialize<OpenAIImageUsage>(Json) : null };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        Set(payload, "model", request.Model);
        Optional(payload, "prompt", request.Prompt);
        Optional(payload, "resolution", request.Resolution);
        Optional(payload, "aspect_ratio", request.AspectRatio);
        Optional(payload, "duration", request.Duration);
        Optional(payload, "generate_audio", request.GenerateAudio);
        var first = request.Image ?? request.FrameImages?.FirstOrDefault(frame => frame.FrameType.Equals("first_frame", StringComparison.OrdinalIgnoreCase))?.Image;
        if (first is not null) Set(payload, "image", VideoInput(first));
        if (request.InputReferences is { } references && references.Any()) Set(payload, "reference_images", references.Select(VideoInput).ToArray());
        var result = await PostAsync("videos/generations", payload, headers, ct);
        var id = String(result.Body, "job_id") ?? throw new JsonException("EmpirioLabsAI returned no video job ID.");
        var path = VideoPollPath(id, String(result.Body, "poll_url"));
        List<object> warnings = [];
        if (request.Seed is not null) warnings.Add(new { type = "unsupported", feature = "seed" });
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.FrameImages?.Any(frame => frame.FrameType.Equals("last_frame", StringComparison.OrdinalIgnoreCase)) == true)
            warnings.Add(new { type = "unsupported", feature = "lastFrame" });
        return new() { Operation = JsonSerializer.Serialize(new VideoJob(id, path), Json), Warnings = warnings,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, SafeMedia(result.Body)), Response = new() { ModelId = request.Model,
                Timestamp = DateTime.UtcNow, Headers = result.Headers } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<VideoJob>(operation, Json) ?? throw new ProviderRequestException("Invalid EmpirioLabsAI video operation.");
        var result = await ReadAsync(HttpMethod.Get, VideoPollPath(job.Id, job.Path), null, headers, ct);
        var metadata = NativeMediaOptions.Metadata(Id, SafeMedia(result.Body));
        var response = new HeaderResponseData { ModelId = String(result.Body, "model") ?? Id, Timestamp = DateTime.UtcNow, Headers = result.Headers };
        var status = Status(result.Body);
        if (Failed(status)) return new VideoOperationErrorResult { Error = Error(result.Body), ProviderMetadata = metadata, Response = response };
        if (status is not ("completed" or "succeeded")) return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        using var delivery = CreateClient(Assets);
        List<VideoOperationVideoData> videos = [];
        var remaining = VideoLimit;
        foreach (var url in VideoUrls(PayloadRoot(result.Body)).Distinct(StringComparer.Ordinal))
        {
            var (data, mime, size) = await OutputAsync(delivery, url, "video/mp4", remaining, ct);
            remaining -= size;
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return videos.Count > 0 ? new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = metadata, Response = response }
            : new VideoOperationErrorResult { Error = "EmpirioLabsAI returned no video.", ProviderMetadata = metadata, Response = response };
    }

    private sealed record VideoJob(string Id, string Path);
    private static readonly Uri VideoBase = new("https://api.empiriolabs.ai/v1/");
    private static string VideoPollPath(string id, string? value)
    {
        var fallback = JobPath(id);
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        if (value.StartsWith("v1/", StringComparison.Ordinal)) value = "/" + value;
        if (!Uri.TryCreate(VideoBase, value, out var url) || url.Scheme != Uri.UriSchemeHttps || url.Host != VideoBase.Host
            || !url.IsDefaultPort || url.UserInfo.Length != 0 || url.Fragment.Length != 0
            || url.AbsolutePath != $"/v1/{fallback}")
            throw new JsonException("Invalid EmpirioLabsAI video poll URL.");
        return url.PathAndQuery;
    }

    private static IEnumerable<string> VideoUrls(JsonElement node, string? property = null)
    {
        if (node.ValueKind == JsonValueKind.String && (property is "url" || property?.Contains("video", StringComparison.OrdinalIgnoreCase) == true)
            && node.GetString() is { } value && (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("data:video/", StringComparison.OrdinalIgnoreCase))) yield return value;
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var url in node.EnumerateArray().SelectMany(item => VideoUrls(item, property))) yield return url;
        else if (node.ValueKind == JsonValueKind.Object)
            foreach (var url in node.EnumerateObject().SelectMany(field => VideoUrls(field.Value, field.Name))) yield return url;
    }

    private static string VideoInput(VideoFile file) => file switch
    {
        VideoFileUrl url => PublicMediaDelivery.RequirePublicHttpsUri(url.Url).AbsoluteUri,
        { Data: { Length: > 0 } data, MediaType: { Length: > 0 } type } => data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? data : $"data:{type};base64,{data}",
        _ => throw new ProviderRequestException("Unsupported EmpirioLabsAI video reference.", 422)
    };

    private static string ImageRef(string? value) => value?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) == true
        ? value : value is null ? throw new ProviderRequestException("EmpirioLabsAI image references require an image URL, not file_id.", 422)
        : PublicMediaDelivery.RequirePublicHttpsUri(value).AbsoluteUri;

    private static async Task<string> InlineImageAsync(IFormFile file, CancellationToken ct)
    {
        if (!file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("Expected an image upload.", 415);
        await using var stream = file.OpenReadStream();
        return $"data:{file.ContentType};base64,{await BoundedBase64Async(stream, ImageLimit, ct)}";
    }

    private static async Task<(string Data, string Mime, int Size)> OutputAsync(HttpClient assets, string value, string mime, int limit, CancellationToken ct)
    {
        if (limit <= 0) throw new JsonException("EmpirioLabsAI returned oversized media.");
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma is < 12 or > 96 || !value[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new JsonException("Invalid EmpirioLabsAI media data URL.");
            mime = value[5..(comma - 7)];
            value = value[(comma + 1)..];
        }
        else if (Uri.TryCreate(value, UriKind.Absolute, out _))
            (value, mime) = await PublicMediaDelivery.DownloadAsync(assets, value, mime, limit, ct);
        var bytes = Decode(value, limit);
        return (Convert.ToBase64String(bytes), mime, bytes.Length);
    }

    private static byte[] Decode(string value, int limit)
    {
        if (value.Length > (limit + 2) / 3 * 4) throw new JsonException("EmpirioLabsAI returned oversized media.");
        try
        {
            var decoded = Convert.FromBase64String(value);
            return decoded.Length > 0 && decoded.Length <= limit ? decoded : throw new JsonException("Invalid EmpirioLabsAI media size.");
        }
        catch (FormatException error) { throw new JsonException("Invalid EmpirioLabsAI base64 media.", error); }
    }

    private static long? Long(JsonElement body, string name) => Property(body, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt64(out var number) ? number : null;
    private static void Optional<T>(Dictionary<string, JsonElement> payload, string name, T value)
    {
        if (value is not null) Set(payload, name, value);
    }
}
