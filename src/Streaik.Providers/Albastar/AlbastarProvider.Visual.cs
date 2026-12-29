using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AlbastarProvider
{
    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request.Model, request.Prompt, request.Size, request.N, request.OutputFormat, request.ResponseFormat,
            request.AdditionalProperties, null, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request.Model, request.Prompt, request.Size, request.N, request.OutputFormat,
            request.AdditionalProperties?.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } format ? format.GetString() : null,
            request.AdditionalProperties, request, headers, ct);

    private async Task<OpenAIImagesResponse> ImagesAsync(string model, string prompt, string? size, int? count, string? format,
        string? responseFormat, IReadOnlyDictionary<string, JsonElement>? options, OpenAIImageEditRequest? edit,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Job("image", model, ToObject(NativeMediaOptions.Read(Id, options, Controls)), out var parameters);
        parameters["prompt"] = prompt;
        if (parameters.Remove("aspect_ratio", out var aspect)) parameters["aspect"] ??= aspect;
        if (count.HasValue) parameters["count"] ??= count.Value;
        if (format is not null) parameters["format"] ??= format == "jpeg" ? "jpg" : format;
        if (size is not (null or "auto"))
        {
            if (size.Split('x') is not [var w, var h] || !int.TryParse(w, out var width) || !int.TryParse(h, out var height))
                throw new ProviderRequestException("Expected image size WIDTHxHEIGHT.");
            parameters["width"] ??= width;
            parameters["height"] ??= height;
        }
        if (edit is not null)
        {
            if (edit.MaskFile is not null || edit.Mask is not null) throw new ProviderRequestException("Albastar does not support masks.", 422);
            var total = (edit.ImageFiles?.Count() ?? 0) + (edit.Images?.Length ?? 0);
            var multi = model == "minimax-h3-image";
            if (total < 1 || total > (multi ? 16 : 1)) throw new ProviderRequestException("Invalid number of Albastar reference images.");
            var images = new JsonArray();
            foreach (var file in edit.ImageFiles ?? [])
            {
                using var form = new MultipartFormDataContent();
                AddFile(form, "file", file);
                images.Add(await UploadAsync(form, ct));
            }
            foreach (var image in edit.Images ?? []) images.Add(await ImageReferenceAsync(image.ImageUrl ?? image.FileId, ct));
            if (multi) parameters["images"] = images;
            else parameters["init_image"] = images[0]!.DeepClone();
        }

        var job = await WaitAsync(Media, body, null, headers, ct);
        using var delivery = CreateClient(Assets);
        var data = new List<OpenAIImageData>();
        var remaining = InlineLimit;
        foreach (var item in Array(Property(job.Body, "results")))
        {
            var url = String(item, "url") ?? throw new JsonException("Missing Albastar image URL.");
            var mime = String(item, "content_type") ?? "image/png";
            if (!mime.StartsWith("image/", StringComparison.Ordinal) || url.Contains(ApiKey(), StringComparison.Ordinal))
                throw new JsonException("Invalid Albastar image result.");
            if (responseFormat == "url")
            {
#pragma warning disable CS0618 // Explicit OpenAI URL response.
                data.Add(new() { Url = PublicMediaDelivery.RequirePublicHttpsUri(url).AbsoluteUri });
#pragma warning restore CS0618
            }
            else
            {
                var (bytes, actual) = await PublicMediaDelivery.DownloadBytesAsync(delivery, url, mime, remaining, ct);
                remaining -= bytes.Count;
                mime = actual;
                data.Add(new() { B64Json = Convert.ToBase64String(bytes.AsSpan()) });
            }
            format = mime[6..];
        }
        if (data.Count == 0) throw new JsonException("Missing Albastar images.");
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = data, OutputFormat = format,
            AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", JobMetadata(job)) };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.N is > 1) throw new ProviderRequestException("Albastar returns one video per job.", 422);
        var body = Job("video", request.Model, ToObject(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls)), out var parameters);
        parameters["prompt"] = request.Prompt;
        if (request.Resolution is { } resolution) parameters["resolution"] ??= resolution;
        if (request.AspectRatio is { } aspect) parameters["aspect"] ??= aspect;
        if (request.Duration is { } duration) parameters["duration_s"] ??= duration;
        if (request.GenerateAudio is { } audio) parameters["audio"] ??= audio;
        if (request.Fps is { } fps) parameters["fps"] ??= fps;
        if (request.Seed is { } seed) parameters["seed"] ??= seed;
        var frames = (request.FrameImages ?? []).ToArray();
        var references = (request.InputReferences ?? []).Concat(frames.Select(f => f.Image)).ToList();
        if (request.Image is not null) references.Add(request.Image);
        if (frames.Any(f => f.FrameType != "first_frame") || references.Count > 1 || references.Count == 1 && parameters.ContainsKey("first_frame"))
            throw new ProviderRequestException("Albastar accepts a single first frame.", 422);
        if (references.Count == 1) parameters["first_frame"] = await ImageReferenceAsync(NativeVideoMedia.Input(references[0], "image", true), ct);
        var path = Media;
        if (body.Remove("wait", out var wait) && wait?.GetValueKind() == JsonValueKind.Number) path += "?wait=" + wait.ToJsonString();
        var job = await JobRequestAsync(path, body, headers, ct);
        return new() { Operation = JobId(job.Body, Media), ProviderMetadata = JobMetadata(job),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = job.Headers } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation) || !operation.StartsWith("mj_", StringComparison.Ordinal))
            throw new ProviderRequestException("Invalid Albastar video operation.");
        var job = await JobRequestAsync($"{Media}/{operation}?wait=30", null, headers, ct);
        if (JobId(job.Body, Media) != operation || String(job.Body, "kind") != "video") throw new JsonException("Unexpected Albastar video job.");
        var state = String(job.Body, "state");
        VideoOperationStatusResult result;
        if (Pending(state)) result = new VideoOperationPendingResult();
        else if (state == "done")
        {
            using var delivery = CreateClient(Assets);
            var url = String(Result(job.Body), "url") ?? throw new JsonException("Missing Albastar video URL.");
            result = await NativeVideoMedia.DownloadAsync(delivery, url, "mp4", ct);
        }
        else result = new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(job.Body, ApiKey(), "Albastar video failed.") };
        result.ProviderMetadata = JobMetadata(job);
        result.Response = new() { ModelId = String(job.Body, "model")!, Timestamp = DateTime.UtcNow, Headers = job.Headers };
        return result;
    }
}
