using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.EvoLinkAI;

internal sealed partial class EvoLinkAIProvider : IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider, IVideoProvider
{
    private const int AudioLimit = 32 * 1024 * 1024;
    private const int VideoLimit = 64 * 1024 * 1024;

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request.Model, request.Prompt, request.N, request.Size, request.Quality, request.Background,
            request.OutputFormat, request.AdditionalProperties, [], [], null, null, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request.Model, request.Prompt, request.N, request.Size, request.Quality, request.Background,
            request.OutputFormat, request.AdditionalProperties, (request.Images ?? []).Select(image => image.ImageUrl).ToArray(),
            request.ImageFiles ?? [], request.Mask?.ImageUrl, request.MaskFile, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageEvents(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageEvents(EditImageAsync(request, headers, ct), true, ct);

    private static async IAsyncEnumerable<JsonElement> ImageEvents(Task<OpenAIImagesResponse> result, bool edit, [EnumeratorCancellation] CancellationToken ct)
    {
        var images = await result;
        foreach (var image in images.Data ?? [])
        {
            ct.ThrowIfCancellationRequested();
            yield return CompletedImage(new() { Data = [image], Created = images.Created, OutputFormat = images.OutputFormat,
                Background = images.Background, Quality = images.Quality, Size = images.Size, AdditionalProperties = images.AdditionalProperties }, edit);
        }
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string model, string? prompt, int? n, string? size, string? quality, string? background,
        string? outputFormat, Dictionary<string, JsonElement>? options, string?[] urls, IFormFile[] files, string? mask, IFormFile? maskFile,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("EvoLinkAI images require a prompt.");
        _ = ApiKey();
        var body = Options(options);
        Set(body, "model", model);
        Set(body, "prompt", prompt);
        if (size is null && body.Remove("aspect_ratio", out var ratio) && ratio.ValueKind == JsonValueKind.String) size = ratio.GetString();
        if (size is not null) Set(body, "size", size);
        if (quality is not null) Set(body, "quality", quality);
        if (n is not null) Set(body, "n", n);
        var refs = new List<string>();
        foreach (var url in urls) refs.Add(await UploadAsync(url, "image/png", null, headers, ct));
        foreach (var file in files) refs.Add(await UploadFileAsync(file, headers, ct));
        if (refs.Count > 0) Set(body, "image_urls", refs);
        if (maskFile is not null) Set(body, "mask_url", await UploadFileAsync(maskFile, headers, ct));
        else if (mask is not null) Set(body, "mask_url", await UploadAsync(mask, "image/png", "mask.png", headers, ct));

        var (started, current) = await RunAsync("images/generations", body, "image", headers, ct);
        using var delivery = CreateClient(Assets);
        var images = new List<OpenAIImageData>();
        var remaining = ImageLimit;
        string? mime = null;
        foreach (var output in Results(current.Body, "image"))
        {
            var fallback = (Extension(output.Data) ?? output.Format ?? outputFormat)?.TrimStart('.').ToLowerInvariant() switch
                { "webp" or "image/webp" => "image/webp", "jpg" or "jpeg" or "image/jpeg" => "image/jpeg", _ => "image/png" };
            var (data, type) = await OutputAsync(delivery, output.Data, fallback, remaining, ct);
            mime ??= type;
            remaining -= Base64Length(data);
            images.Add(new() { B64Json = data });
        }
        if (images.Count == 0) throw new JsonException("EvoLinkAI returned no image output.");
        return new() { Created = Timestamp(current.Body).ToUnixTimeSeconds(), Data = images, Size = size, Quality = quality,
            Background = background, OutputFormat = mime switch { "image/jpeg" => "jpeg", "image/webp" => "webp", _ => "png" },
            AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", Metadata(current, started)) };
    }

    private async Task<string> UploadFileAsync(IFormFile file, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("An image upload is required.", 415);
        if (file.Length > ImageLimit) throw new ProviderRequestException("EvoLinkAI image upload is too large.", 413);
        await using var stream = file.OpenReadStream();
        var data = await BoundedBase64Async(stream, ImageLimit, ct);
        return await UploadAsync(data, file.ContentType, Path.GetFileName(file.FileName), headers, ct);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct); // EvoLinkAI delivers only a completed audio job.

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("EvoLinkAI speech requires text.");
        var body = Options(request.AdditionalProperties);
        Set(body, "model", request.Model);
        Set(body, "prompt", request.Input);
        if (!string.IsNullOrWhiteSpace(request.ResponseFormat)) Set(body, "format", request.ResponseFormat);
        if (request.Speed is { } speed) Set(body, "speech_rate", speed);
        if (!string.IsNullOrWhiteSpace(request.Voice))
        {
            if (request.Model.Equals("qwen3-tts-vd", StringComparison.OrdinalIgnoreCase)) Set(body, "voice", request.Voice);
            else Set(body, "audio_references", new[] { request.Voice });
        }
        if (body.Remove("language", out var language)) Set(body, "language_type", language);
        var requested = body.GetValueOrDefault("format", body.GetValueOrDefault("output_format"));
        var (started, current) = await RunAsync("audios/generations", body, "audio", headers, ct);
        var output = Results(current.Body, "audio").FirstOrDefault() ?? throw new JsonException("EvoLinkAI returned no audio output.");
        using var delivery = CreateClient(Assets);
        var format = requested.ValueKind == JsonValueKind.String ? requested.GetString() : null;
        var hint = (Extension(output.Data) ?? output.Format ?? format)?.TrimStart('.').ToLowerInvariant();
        var mime = hint switch
        {
            "wav" => "audio/wav", "ogg" or "ogg_opus" => "audio/ogg", "opus" => "audio/opus", "aac" => "audio/aac", "m4a" => "audio/mp4",
            "flac" => "audio/flac", "pcm" or "pcm16" => "audio/pcm", { } typeHint when typeHint.StartsWith("audio/") => typeHint, _ => "audio/mpeg"
        };
        var (data, type) = await OutputAsync(delivery, output.Data, mime, AudioLimit, ct);
        var audio = new ByteArrayContent(Convert.FromBase64String(data));
        audio.Headers.ContentType = new(type);
        return new SpeechProviderResponse(audio, Metadata(current, started));
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("EvoLinkAI video requires a prompt.");
        _ = ApiKey();
        var body = Options(request.ProviderOptions, scoped: true);
        Set(body, "model", request.Model);
        Set(body, "prompt", request.Prompt);
        if (request.Duration is { } duration) Set(body, "duration", duration);
        if (request.Resolution is { } resolution) Set(body, "quality", resolution);
        if (request.AspectRatio is { } aspectRatio) Set(body, "aspect_ratio", aspectRatio);
        if (request.Seed is { } seed) Set(body, "seed", seed);
        if (request.N is { } n) Set(body, "n", n);
        if (request.GenerateAudio is { } generateAudio) Set(body, "generate_audio", generateAudio);
        var first = request.FrameImages?.FirstOrDefault(frame => frame.FrameType.Equals("first_frame", StringComparison.OrdinalIgnoreCase))?.Image ?? request.Image;
        var last = request.FrameImages?.FirstOrDefault(frame => frame.FrameType.Equals("last_frame", StringComparison.OrdinalIgnoreCase))?.Image;
        if (first is not null) Set(body, "image_start", await UploadVideoRef(first, "first-frame.png"));
        if (last is not null) Set(body, "image_end", await UploadVideoRef(last, "last-frame.png"));
        var refs = new List<string>();
        foreach (var reference in request.InputReferences ?? []) refs.Add(await UploadVideoRef(reference, null));
        if (refs.Count > 0) Set(body, "image_urls", refs);

        var job = await SubmitAsync("videos/generations", body, "video", headers, ct);
        if (!ValidId(job.Id)) throw new JsonException("EvoLinkAI returned no safe video task ID.");
        if (job.Failed) throw new IOException(Error(job));
        return new() { Operation = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoTask(job.Id!, request.Model), MediaHttp.Json)),
            Warnings = request.Fps is null ? [] : [new { type = "unsupported", feature = "fps" }], ProviderMetadata = Metadata(job, job),
            Response = new() { ModelId = request.Model, Timestamp = Timestamp(job.Body).UtcDateTime, Headers = job.Headers } };

        Task<string> UploadVideoRef(VideoFile file, string? name) => UploadAsync(file is VideoFileUrl url ? url.Url : file.Data,
            file.MediaType ?? "image/png", name, headers, ct);
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var reference = DecodeVideoTask(operation);
        var job = await ReadJobAsync(reference.Id, "video", headers, ct);
        var response = new HeaderResponseData { ModelId = reference.Model, Timestamp = Timestamp(job.Body).UtcDateTime, Headers = job.Headers };
        var metadata = Metadata(job);
        if (job.Failed) return new VideoOperationErrorResult { Error = Error(job), ProviderMetadata = metadata, Response = response };
        if (!job.Succeeded) return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };

        using var delivery = CreateClient(Assets);
        var videos = new List<VideoOperationVideoData>();
        var remaining = VideoLimit;
        foreach (var output in Results(job.Body, "video"))
        {
            var fallback = (Extension(output.Data) ?? output.Format)?.TrimStart('.').ToLowerInvariant() switch
                { "webm" or "video/webm" => "video/webm", "mov" or "video/quicktime" => "video/quicktime", "mkv" or "video/x-matroska" => "video/x-matroska", _ => "video/mp4" };
            var (data, type) = await OutputAsync(delivery, output.Data, fallback, remaining, ct);
            remaining -= Base64Length(data);
            videos.Add(new() { Type = "base64", Data = data, MediaType = type });
        }
        return videos.Count == 0 ? new VideoOperationErrorResult { Error = "EvoLinkAI returned no video output.", ProviderMetadata = metadata, Response = response }
            : new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = metadata, Response = response };
    }

    private static VideoTask DecodeVideoTask(string operation)
    {
        try
        {
            if (operation.Length <= 4096 && JsonSerializer.Deserialize<VideoTask>(WebEncoders.Base64UrlDecode(operation), MediaHttp.Json) is { } job
                && ValidId(job.Id) && !string.IsNullOrWhiteSpace(job.Model)) return job;
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid EvoLinkAI operation.");
    }

    private static int Base64Length(string data) => data.Length / 4 * 3 - (data.EndsWith("==") ? 2 : data.EndsWith('=') ? 1 : 0);
    private static string? Extension(string output) => Uri.TryCreate(output, UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
        && Path.GetExtension(url.AbsolutePath) is { Length: > 0 } extension ? extension : null;
    private static DateTimeOffset Timestamp(JsonElement body)
    {
        var value = Property(body, "created");
        if (value.ValueKind == JsonValueKind.Undefined) value = Property(Property(body, "data"), "created");
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var utc) && utc is > 0 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(utc) : DateTimeOffset.UtcNow;
    }
    private sealed record VideoTask(string Id, string Model);
}
