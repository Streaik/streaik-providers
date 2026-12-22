using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Inferel;

internal sealed partial class InferelProvider : IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    private const int MediaLimit = NativeVideoMedia.InlineLimit;
    private static readonly HashSet<string> MediaFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "response_format", "partial_images", "input", "payload" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.ResponseFormat, request.AdditionalProperties, [], null, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var files = (request.Images ?? []).Select(image => ImageInput(image.ImageUrl, image.FileId)).ToList();
        foreach (var file in request.ImageFiles ?? []) files.Add(await FormInput(file, ct));
        if (request.MaskFile is not null && request.Mask is not null) throw new ProviderRequestException("Provide one Inferel image mask.");
        var mask = request.MaskFile is { } upload ? await FormInput(upload, ct)
            : request.Mask is { } reference ? ImageInput(reference.ImageUrl, reference.FileId) : null;
        return await ImageAsync(request.Model, request.Prompt, request.Size, request.N, null, request.AdditionalProperties, files, mask, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data ?? []) yield return NativeMediaOptions.CompletedImage(result, false, image.B64Json ?? throw new JsonException("Missing image data."));
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var image in result.Data ?? []) yield return NativeMediaOptions.CompletedImage(result, true, image.B64Json ?? throw new JsonException("Missing image data."));
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string? prompt, string? size, int? count, string? responseFormat,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyList<MediaInput> files, MediaInput? mask,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            var token = budget.Token;
            var job = await PrepareMedia(model, prompt, "image", NativeMediaOptions.Read(Id, options, MediaFields, legacyMetadata: true), token);
            job.Dimensions(size);
            job.Option(count, "n", "num_images");
            job.Map("aspectRatio", "aspect_ratio");
            if (files.Count > 0) await AddImages(job, files, headers, token);
            if (mask is not null) await AddInput(job, mask, ["mask_url", "mask"], headers, token);
            var body = await QueuePost("requests", new { model, payload = job.Payload }, headers, token);
            if (!Terminal(body))
            {
                var path = "requests/" + Segment(Required(body, "request_id"));
                while (!Terminal(body))
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                    body = await QueueGet(path, token);
                }
            }
            if (Status(body) != "success") throw new ProviderRequestException(NativeVideoMedia.Failure(body, ApiKey(), "Inferel image job failed."), 502);
            var urls = Outputs(body, "image");
            using var assets = CreateClient(Assets);
            var data = new List<OpenAIImageData>();
            string? outputFormat = null;
            var remaining = MediaLimit;
            foreach (var url in urls)
            {
                _ = PublicMediaDelivery.RequirePublicHttpsUri(url);
                if (responseFormat == "url")
                {
#pragma warning disable CS0618 // The existing image contract supports explicitly requested URLs.
                    data.Add(new() { Url = url });
#pragma warning restore CS0618
                }
                else
                {
                    var (base64, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, "image/png", remaining, token);
                    remaining -= DecodedSize(base64);
                    outputFormat ??= mime[6..];
                    data.Add(new() { B64Json = base64 });
                }
            }
            var raw = NativeMediaOptions.SafeMediaResult(body, ApiKey(), urls);
            var metadata = NativeTextTask.Metadata(Id, raw);
            if (job.Warnings.Count != 0) metadata["warnings"] = JsonSerializer.SerializeToElement(job.Warnings, Json);
            return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = data, OutputFormat = outputFormat, AdditionalProperties = metadata };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        { throw new ProviderRequestException("Inferel image job did not complete within ten minutes.", 504); }
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var frames = request.FrameImages?.ToArray() ?? [];
        if (frames.GroupBy(x => x.FrameType).Any(g => g.Count() > 1) || request.Image is not null && frames.Any(x => x.FrameType == "first_frame"))
            throw new ProviderRequestException("Provide at most one input per Inferel video frame.");
        var job = await PrepareMedia(request.Model, request.Prompt, "video", NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, MediaFields), ct);
        job.Dimensions(request.Resolution);
        job.Option(request.AspectRatio, "aspect_ratio");
        job.Option(request.Seed, "seed");
        job.Option(request.N, "n", "num_videos");
        job.Option(request.Duration, "duration");
        job.Option(request.Fps, "fps");
        job.Option(request.GenerateAudio, "generate_audio");
        if (request.Image is { } image) await AddInput(job, VideoInput(image), ["image_url", "image", "first_frame_url"], headers, ct);
        foreach (var frame in frames)
            await AddInput(job, VideoInput(frame.Image), frame.FrameType switch
            {
                "first_frame" => ["first_frame_url", "image_url", "image"],
                "last_frame" => ["last_frame_url", "end_image_url"],
                _ => throw new ProviderRequestException("Unsupported Inferel video frame.", 422)
            }, headers, ct);
        if (request.InputReferences?.Select(VideoInput).ToArray() is { Length: > 0 } references)
            await AddImages(job, references, headers, ct);
        var body = await QueuePost("requests", new { model = request.Model, payload = job.Payload }, headers, ct);
        return new() { Operation = Required(body, "request_id"), Warnings = job.Warnings, ProviderMetadata = VideoMetadata(body),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = await QueueGet("requests/" + Segment(operation), ct);
        var metadata = VideoMetadata(body);
        var info = new HeaderResponseData { ModelId = String(body, "model") ?? Id, Timestamp = DateTime.UtcNow };
        if (!Terminal(body)) return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = info };
        if (Status(body) != "success") return new VideoOperationErrorResult { ProviderMetadata = metadata, Response = info,
            Error = NativeVideoMedia.Failure(body, ApiKey(), "Inferel video job failed.") };
        using var assets = CreateClient(Assets);
        var results = new List<VideoOperationVideoData>();
        var remaining = MediaLimit;
        foreach (var url in Outputs(body, "video"))
        {
            var (base64, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, "video/mp4", remaining, ct);
            remaining -= DecodedSize(base64);
            results.Add(new() { Type = "base64", Data = base64, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = results, ProviderMetadata = metadata, Response = info };
    }

    private Dictionary<string, JsonElement> VideoMetadata(JsonElement body)
        => NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(body, ApiKey(),
            Array(Property(Property(body, "outcome"), "media_urls")).Select(x => String(x, "url")).OfType<string>()));

    private async Task<MediaJob> PrepareMedia(string model, string? prompt, string kind, Dictionary<string, JsonElement> payload, CancellationToken ct)
    {
        var detail = await ModelDetail(model, ct);
        if (MediaType(detail, model) is { } actual && actual != kind) throw new ProviderRequestException($"Inferel model is not a {kind} model.", 422);
        var schema = new[] { "parameters", "input_schema", "parameter_schema" }.Select(name => Property(detail, name)).FirstOrDefault(x => x.ValueKind is not JsonValueKind.Undefined);
        var fields = schema.ValueKind switch
        {
            JsonValueKind.Array => schema.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : Required(x, "name")),
            JsonValueKind.Object => (Property(schema, "properties").ValueKind == JsonValueKind.Object ? Property(schema, "properties") : schema).EnumerateObject().Select(x => x.Name),
            JsonValueKind.Undefined or JsonValueKind.Null => Enumerable.Empty<string>(),
            _ => throw new JsonException("Inferel returned an invalid parameter schema.")
        };
        var job = new MediaJob(payload, fields.ToHashSet(StringComparer.Ordinal));
        if (!payload.ContainsKey("prompt") && !payload.ContainsKey("text"))
        {
            if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Inferel media requires a prompt.");
            var name = job.Fields.Contains("text") ? "text" : job.Fields.Contains("prompt") || kind == "video" ? "prompt" : "text";
            NativeMediaOptions.Set(payload, name, prompt);
        }
        return job;
    }

    private async Task AddImages(MediaJob job, IReadOnlyList<MediaInput> files, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        string[] names = ["image_urls", "images", "reference_image_urls"];
        if (names.Any(job.Payload.ContainsKey)) return;
        if (names.FirstOrDefault(job.Fields.Contains) is { } field)
        {
            var urls = new List<string>();
            foreach (var file in files) urls.Add(await InputUrl(job, file, headers, ct));
            NativeMediaOptions.Set(job.Payload, field, urls);
        }
        else if (files.Count == 1) await AddInput(job, files[0], ["image_url", "image"], headers, ct);
        else throw new ProviderRequestException("Inferel model does not expose a compatible image list field.", 422);
    }

    private async Task AddInput(MediaJob job, MediaInput file, string[] names, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (names.Any(job.Payload.ContainsKey)) return;
        var field = names.FirstOrDefault(job.Fields.Contains) ?? throw new ProviderRequestException($"Inferel model does not expose {string.Join('/', names)}.", 422);
        NativeMediaOptions.Set(job.Payload, field, await InputUrl(job, file, headers, ct));
    }

    private async Task<string> InputUrl(MediaJob job, MediaInput file, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (WebTaskInput.HttpUrl(file.Source) is { } url) return url; // The provider, not the gateway, reads client URLs.
        if (file.Source.Length > job.Remaining * 4L / 3 + 256) throw new ProviderRequestException("Inferel input exceeds the upload limit.", 413);
        var data = file.Source.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(file.Source, null)
            : EmbeddedAttachment.FromBase64(file.Source, file.MediaType, null);
        if ((job.Remaining -= data.Bytes.Length) < 0) throw new ProviderRequestException("Inferel input exceeds the upload limit.", 413);
        var fileType = data.MediaType.ToLowerInvariant() switch
        {
            "image/png" => "png", "image/jpeg" => "jpeg", "image/jpg" => "jpg", "video/mp4" => "mp4", "audio/mpeg" => "mp3", "audio/wav" => "wav",
            _ => throw new ProviderRequestException("Inferel does not support this upload media type; use a hosted input.", 415)
        };
        var upload = await QueuePost("upload-url", new { file_type = fileType }, headers, ct);
        using var assets = CreateClient(Assets);
        using var request = new HttpRequestMessage(HttpMethod.Put, PublicMediaDelivery.RequirePublicHttpsUri(Required(upload, "upload_url"))) { Content = new ByteArrayContent(data.Bytes) };
        request.Content.Headers.ContentType = new(data.MediaType);
        using var response = await assets.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new ProviderRequestException("Inferel asset upload failed.", 502);
        var publicUrl = Required(upload, "public_url");
        _ = PublicMediaDelivery.RequirePublicHttpsUri(publicUrl);
        return publicUrl;
    }

    private async Task<JsonElement> QueuePost<T>(string path, T body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient(Queue);
        return await NativeHttp.PostAsync<T, JsonElement>(client, path, body, Bearer(ApiKey()), headers, Json, ct);
    }

    private static MediaInput ImageInput(string? url, string? id) => id is null && !string.IsNullOrWhiteSpace(url)
        ? new(url, "image/png") : throw new ProviderRequestException("Inferel requires inline images or hosted URLs, not file IDs.", 422);
    private static MediaInput VideoInput(VideoFile file) => new((file is VideoFileUrl url ? url.Url : file.Data)
        ?? throw new ProviderRequestException("Missing Inferel video reference."), file.MediaType);

    private static async Task<MediaInput> FormInput(IFormFile file, CancellationToken ct)
    {
        if (file.Length > MediaLimit) throw new ProviderRequestException("Inferel input exceeds the upload limit.", 413);
        await using var body = file.OpenReadStream();
        return new(await BoundedBase64Async(body, MediaLimit, ct), file.ContentType);
    }

    private static string[] Outputs(JsonElement body, string kind)
    {
        var urls = Array(Property(Property(body, "outcome"), "media_urls")).Where(x => String(x, "type") == kind).Select(x => Required(x, "url")).ToArray();
        return urls.Length > 0 ? urls : throw new JsonException($"Inferel job returned no {kind} output.");
    }

    private static string Required(JsonElement row, string name) => String(row, name) is { Length: > 0 } value ? value : throw new JsonException($"Inferel returned no {name}.");
    private static string Status(JsonElement row) => Required(row, "status").ToLowerInvariant();
    private static bool Terminal(JsonElement row) => Status(row) is "success" or "failed" or "cancelled" or "canceled";
    private static int DecodedSize(string data) => data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
    private sealed record MediaInput(string Source, string? MediaType);

    private sealed class MediaJob(Dictionary<string, JsonElement> payload, HashSet<string> fields)
    {
        internal Dictionary<string, JsonElement> Payload { get; } = payload;
        internal HashSet<string> Fields { get; } = fields;
        internal List<object> Warnings { get; } = [];
        internal int Remaining { get; set; } = MediaLimit;

        internal void Option<T>(T value, params string[] names)
        {
            if (value is null || names.Any(Payload.ContainsKey)) return;
            if (names.FirstOrDefault(Fields.Contains) is { } field) NativeMediaOptions.Set(Payload, field, value);
            else Warnings.Add(new { type = "unsupported", feature = names[0], details = "Use this model's native Inferel options." });
        }

        internal void Map(string alias, string name)
        {
            if (Payload.Remove(alias, out var value)) Option(value, name);
        }

        internal void Dimensions(string? size)
        {
            if (size is null || Payload.ContainsKey("size") || Payload.ContainsKey("resolution")) return;
            if (!Fields.Contains("size") && Fields.Contains("width") && Fields.Contains("height"))
            {
                var parts = size.Split('x', 'X');
                if (parts.Length != 2 || !int.TryParse(parts[0], out var width) || !int.TryParse(parts[1], out var height) || width <= 0 || height <= 0)
                    throw new ProviderRequestException("Inferel dimensions must be WIDTHxHEIGHT.");
                Option(width, "width");
                Option(height, "height");
            }
            else Option(size, "size", "resolution");
        }
    }
}
