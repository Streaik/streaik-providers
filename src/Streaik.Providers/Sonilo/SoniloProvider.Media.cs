using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SoniloProvider
{
    internal const int PollSeconds = 10;
    private const int AssetLimit = 32 * 1024 * 1024;

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(Media.TryGetValue(model, out var item) && item.Image);

    private static Dictionary<string, JsonElement> Parameters(IReadOnlyDictionary<string, JsonElement>? options, params string[] names)
    {
        var fields = MediaJobs.Options(Id, options, ["params", .. names]);
        if (!fields.Remove("params", out var native)) return fields;
        if (native.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Sonilo params must be an object.", 422);
        foreach (var field in native.EnumerateObject())
            if (names.Contains(field.Name)) fields[field.Name] = field.Value;
        return fields;
    }

    private async Task<JsonElement> JobAsync(string? operation, object? body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var result = operation is null
            ? await NativeHttp.PostAsync<object, JsonElement>(client, "media/generate", body!, ChatAuth(), headers, Json, ct, errorCode: ErrorCode)
            : await NativeHttp.GetAsync<JsonElement>(client, "media/result?jobId=" + Uri.EscapeDataString(operation), ChatAuth(), ct);
        ValidateEnvelope(result);
        if (String(result, "id") is not { Length: > 0 and <= 256 } id || operation is not null && id != operation
            || String(result, "status") is not ("pending" or "completed" or "failed")) throw new JsonException("Invalid Sonilo job result.");
        return result;
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request.Model, request.Prompt, request.Size, request.N, request.ResponseFormat, request.AdditionalProperties, null, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ImageFiles is { Length: > 0 } || request.MaskFile != null || request.Mask != null || request.Images is not { Length: > 0 })
            throw new ProviderRequestException("Seedream edits require image URLs only.", 422);
        return ImagesAsync(request.Model, request.Prompt, request.Size, request.N, null, request.AdditionalProperties,
            request.Images.Select(i => i.ImageUrl).ToArray(), headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string model, string prompt, string? size, int? count, string? format,
        Dictionary<string, JsonElement>? options, string?[]? images, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!await IsImageModelAsync(model, ct) || count is not (null or 1) || string.IsNullOrWhiteSpace(prompt))
            throw new ProviderRequestException("Select a Sonilo image model and a single prompt.", 422);
        var fields = Parameters(options, "image", "size");
        size ??= NativeMediaOptions.StringOption(fields, "size");
        if (images is null && fields.TryGetValue("image", out var references)) images = references.Deserialize<string[]>();
        if (images is { Length: 0 or > 10 } || images?.Any(url => !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0) == true)
            throw new ProviderRequestException("Seedream accepts up to ten image URLs.", 422);
        var job = await JobAsync(null, new { model, @params = new { prompt, size, image = images } }, headers, ct);
        job = await MediaJobs.PollAsync(job, state => String(state, "status") == "pending" ? PollSeconds : null,
            (state, token) => JobAsync(String(state, "id"), null, headers, token), clock ?? TimeProvider.System, ct);
        if (String(job, "status") == "failed") throw new UpstreamHttpException(System.Net.HttpStatusCode.BadGateway, "Sonilo image generation failed.");
        var urls = Array(Property(Property(job, "resultData"), "data")).Select(row => String(row, "url")
            ?? throw new JsonException("Missing Sonilo image URL.")).ToArray();
        if (urls.Length == 0) throw new JsonException("Missing Sonilo images.");
        var output = new List<OpenAIImageData>();
        using var assets = CreateClient(Assets);
        foreach (var url in urls)
        {
            PublicMediaDelivery.RequirePublicHttpsUri(url);
            if (format == "url")
            {
#pragma warning disable CS0618 // Only for an explicit compatibility request; the default is inline.
                output.Add(new() { Url = url });
#pragma warning restore CS0618
            }
            else
            {
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, "image/png", AssetLimit, ct);
                if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid Sonilo image.");
                output.Add(new() { B64Json = data });
            }
        }
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = output,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(
                NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(job, ApiKey(), urls))) } };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = Parameters(request.ProviderOptions, "ratio", "resolution", "duration", "content");
        if (request.Model != Video || request.N is > 1 || request.Image != null || string.IsNullOrWhiteSpace(request.Prompt) && !fields.ContainsKey("content"))
            throw new ProviderRequestException("Select Seedance 2.5 Flash with a text prompt.", 422);
        fields.TryAdd("content", JsonSerializer.SerializeToElement(new[] { new { type = "text", text = request.Prompt } }));
        if (request.AspectRatio != null) fields.TryAdd("ratio", JsonSerializer.SerializeToElement(request.AspectRatio));
        if (request.Resolution != null) fields.TryAdd("resolution", JsonSerializer.SerializeToElement(request.Resolution));
        if (request.Duration != null) fields.TryAdd("duration", JsonSerializer.SerializeToElement(request.Duration));
        var job = await JobAsync(null, new { model = Video, @params = fields }, headers, ct);
        if (String(job, "status") == "failed") throw new UpstreamHttpException(System.Net.HttpStatusCode.BadGateway, "Sonilo video generation failed.");
        return new() { Operation = String(job, "id")!, ProviderMetadata = VideoMetadata(job),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = Video } };
    }

    private static string? VideoUrl(JsonElement job) => String(Property(Property(job, "resultData"), "content"), "video_url");
    private Dictionary<string, JsonElement> VideoMetadata(JsonElement job)
        => NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(job, ApiKey(), VideoUrl(job)));

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(operation) || operation.Length > 256) throw new ProviderRequestException("Invalid Sonilo operation.");
        var job = await JobAsync(operation, null, headers, ct);
        VideoOperationStatusResult result;
        if (String(job, "status") == "failed") result = new VideoOperationErrorResult { Error = "Sonilo video generation failed." };
        else if (String(job, "status") == "pending") result = new VideoOperationPendingResult();
        else
        {
            using var assets = CreateClient(Assets);
            var url = VideoUrl(job) ?? throw new JsonException("Missing Sonilo video URL.");
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, "video/mp4", AssetLimit, ct);
            if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid Sonilo video.");
            result = new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }] };
        }
        result.ProviderMetadata = VideoMetadata(job);
        result.Response = new() { Timestamp = DateTime.UtcNow, ModelId = Video };
        return result;
    }
}
