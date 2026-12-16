using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers.Octen;

internal sealed partial class OctenProvider : IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider
{
    private const string ImagesPath = "v1/images/generations";
    private const string VideosPath = "v1/videos";
    private const string GroundedPath = "v1/grounded-generation";
    private const string GroundedOperation = "grounded:";
    private const int ImageLimit = 20 * 1024 * 1024;

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(ImageModels.Contains(model, StringComparer.Ordinal) || model is "nano-banana-2" or "nano-banana-pro");

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => request.Model == GroundedImage ? GenerateGroundedImageAsync(request, headers, ct)
            : GenerateInlineImageAsync(ImageBody(request, false), headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await GenerateInlineImageAsync(await EditBodyAsync(request, false, ct), headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SupportsImagePreviews(request.Model, request.OutputFormat)
            ? StreamInlineImageAsync(ImageBody(request, true), headers, ct)
            : CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var stream = SupportsImagePreviews(request.Model, request.OutputFormat);
        var body = await EditBodyAsync(request, stream, ct);
        var source = stream ? StreamInlineImageAsync(body, headers, ct)
            : CompatibleImageGeneration.CompleteBatchAsync(GenerateInlineImageAsync(body, headers, ct), true, ct);
        await foreach (var part in source) yield return part;
    }

    private static bool SupportsImagePreviews(string model, string? format)
        => model.StartsWith("openai/gpt-image-", StringComparison.Ordinal) && format != "gif";

    private static Dictionary<string, JsonElement> ImageBody<T>(T request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);
        body["response_format"] = Element("b64_json");
        if (!stream) body.Remove("partial_images");
        return body;
    }

    private async Task<Dictionary<string, JsonElement>> EditBodyAsync(OpenAIImageEditRequest request, bool stream, CancellationToken ct)
    {
        if (request.Model == GroundedImage) throw new ProviderRequestException("Octen grounded images accept a prompt, not edit inputs.", 422);
        var body = ImageBody(request, stream);
        body.Remove("images");
        body.Remove("mask");
        body.Remove("markup");
        using var delivery = CreateClient(Assets);
        var images = new List<string>();
        foreach (var file in request.ImageFiles ?? []) images.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
        foreach (var reference in request.Images ?? []) images.Add(await ReadImageAsync(reference, delivery, ct));
        if (images.Count == 1) body["image"] = Element(images[0]);
        else if (images.Count > 1) body["image"] = Element(images);
        if (!body.ContainsKey("image")) throw new ProviderRequestException("Octen image editing requires a source image.");
        if (request.MaskFile is { } maskFile) body["mask"] = Element(await CompatibleImageGeneration.DataImageAsync(maskFile, ct));
        else if (request.Mask is { } mask) body["mask"] = Element(await ReadImageAsync(mask, delivery, ct));
        if (request.Markup is { } markup) body["markup"] = Element(await ReadImageAsync(markup, delivery, ct));
        return body;
    }

    private static async Task<string> ReadImageAsync(OpenAIImageReference reference, HttpClient delivery, CancellationToken ct)
    {
        if (reference.FileId is not null || reference.ImageUrl is not { Length: > 0 } url)
            throw new ProviderRequestException("Use inline image data, a public HTTPS image URL, or an uploaded file; Octen does not accept file IDs.", 422);
        if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return url;
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "image/png", ImageLimit, ct);
        return $"data:{mime};base64,{data}";
    }

    private async Task<OpenAIImagesResponse> GenerateInlineImageAsync(Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, ImagesPath, body, NativeHttp.Bearer(key), headers, Json, ct);
        CheckNativeError(raw, key);
        return CompatibleImageGeneration.ReadInlineResult(Safe(raw, key), Id, "png");
    }

    private async IAsyncEnumerable<JsonElement> StreamInlineImageAsync(Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, JsonElement>(client, ImagesPath, body,
            NativeHttp.Bearer(key), headers, Json, _ => false, ct))
        {
            var type = String(part, "type");
            yield return Safe(part, key);
            if (type is "image_generation.completed" or "image_edit.completed" or "error" || Property(part, "error").ValueKind == JsonValueKind.Object) yield break;
        }
        throw new JsonException("Octen image stream ended without a completed event.");
    }

    private async Task<OpenAIImagesResponse> GenerateGroundedImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.N is not (null or 1)) throw new ProviderRequestException("Octen grounded generation returns one image per operation.", 422);
        var payload = GroundedBody(NativeMediaOptions.Read(Id, request.AdditionalProperties, GroundedControls), "image", request.Prompt);
        if (request.OutputFormat is { } format) Default(payload, "output_format", format);
        var key = ApiKey();
        using var client = CreateClient();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var (started, _) = await NativeHttp.PostJsonAsync(client, GroundedPath, payload, NativeHttp.Bearer(key), headers, Json, budget.Token);
            CheckNativeError(started, key);
            var id = TaskId(started, "generation_id");
            while (true)
            {
                var (raw, _) = await ReadTaskAsync(client, GroundedPath, id, key, headers, budget.Token);
                switch (String(raw, "status"))
                {
                    case "queued" or "running": await Task.Delay(TimeSpan.FromSeconds(2), budget.Token); continue;
                    case "failed": throw new ProviderRequestException(Failure(raw, key, "Octen grounded image generation failed."), 502);
                    case "succeeded" when String(raw, "output_url") is { } url:
                        using (var delivery = CreateClient(Assets))
                        {
                            var output = String(raw, "output_format") ?? StringFormat(payload, "output_format") ?? "png";
                            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, $"image/{output}", ImageLimit, budget.Token);
                            return new OpenAIImagesResponse
                            {
                                Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = mime[6..], Data = [new() { B64Json = data }],
                                AdditionalProperties = new() { ["providerMetadata"] = Element(MediaMetadata(raw, key, url)) }
                            };
                        }
                    default: throw new JsonException("Octen returned an invalid grounded image result.");
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new ProviderRequestException("Octen grounded image generation timed out.", 504);
        }
    }

    private static readonly HashSet<string> GroundedControls = new(StringComparer.OrdinalIgnoreCase) { "prompt", "modality", "stream", "n" };

    private static Dictionary<string, JsonElement> GroundedBody(Dictionary<string, JsonElement> native, string modality, string prompt)
    {
        var payload = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["modality"] = Element(modality), ["prompt"] = Element(prompt) };
        foreach (var name in new[] { "model", "aspect_ratio", "output_format", "duration" })
            if (native.TryGetValue(name, out var value)) payload[name] = value;
        return payload;
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.N is not (null or 1)) throw new ProviderRequestException("Octen returns one video per operation.", 422);
        var grounded = request.Model == GroundedVideo;
        var native = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, grounded ? GroundedControls : Controls);
        var payload = grounded ? GroundedBody(native, "video", request.Prompt) : native;
        if (grounded)
        {
            if (request.Image is not null || request.FrameImages?.Any() == true || request.InputReferences?.Any() == true)
                throw new ProviderRequestException("Octen grounded video generation uses search references, not uploaded references.", 422);
        }
        else
        {
            NativeMediaOptions.Set(payload, "model", request.Model);
            if (!string.IsNullOrWhiteSpace(request.Prompt)) Default(payload, "prompt", request.Prompt);
            if (request.Resolution is { } resolution) Default(payload, "resolution", NativeResolution(resolution));
            if (request.Seed is { } seed) Default(payload, "seed", seed);
            if (request.GenerateAudio is { } audio) Default(payload, "generate_audio", audio);
            AddVideoInputs(payload, request);
        }

        if (request.AspectRatio is { } ratio) Default(payload, "aspect_ratio", ratio);
        if (request.Duration is { } duration && !payload.ContainsKey("duration"))
        {
            if (duration <= 0 || duration > int.MaxValue || duration != Math.Truncate(duration))
                throw new ProviderRequestException("Octen video duration must be a positive whole number of seconds.");
            Default(payload, "duration", (int)duration);
        }

        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, grounded ? GroundedPath : VideosPath, payload,
            NativeHttp.Bearer(key), headers, Json, ct);
        CheckNativeError(raw, key);
        var id = TaskId(raw, grounded ? "generation_id" : "id");
        return new()
        {
            Operation = grounded ? GroundedOperation + id : id, ProviderMetadata = NativeMediaOptions.Metadata(Id, Safe(raw, key)),
            Response = new() { ModelId = String(raw, "model") ?? request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!) }
        };
    }

    private static string NativeResolution(string value)
    {
        var separator = value.IndexOf('x', StringComparison.OrdinalIgnoreCase);
        if (separator > 0 && int.TryParse(value.AsSpan(0, separator), out var width) && int.TryParse(value.AsSpan(separator + 1), out var height)
            && Math.Min(width, height) is 480 or 720 or 768 or 1080)
            return $"{Math.Min(width, height)}p";
        return value;
    }

    private static void AddVideoInputs(Dictionary<string, JsonElement> body, VideoRequest request)
    {
        if (!body.ContainsKey("frame_images"))
        {
            var frames = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var frame in request.FrameImages ?? [])
                if (frame.FrameType is not ("first_frame" or "last_frame") || !frames.TryAdd(frame.FrameType, Input(frame.Image, "image", true)))
                    throw new ProviderRequestException("Octen accepts one first frame and one last frame.");
            if (request.Image is { } image && !frames.ContainsKey("first_frame")) frames["first_frame"] = Input(image, "image", true);
            if (frames.Count != 0) body["frame_images"] = Element(frames.Select(frame => new { frame_type = frame.Key, image = frame.Value }));
        }
        if (!body.ContainsKey("input_references") && request.InputReferences?.Any() == true)
        {
            var references = request.InputReferences.Select(file => Family(file) switch
            {
                "video" => new Dictionary<string, string> { ["video"] = Input(file, "video", false) },
                "image" => new Dictionary<string, string> { ["image"] = Input(file, "image", true) },
                _ => throw new ProviderRequestException("Octen video references must contain images or video URLs.")
            });
            body["input_references"] = Element(references);
        }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var grounded = operation.StartsWith(GroundedOperation, StringComparison.Ordinal);
        var id = grounded ? operation[GroundedOperation.Length..] : operation;
        if (!ValidId(id)) throw new ProviderRequestException("Invalid Octen video operation ID.");
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await ReadTaskAsync(client, grounded ? GroundedPath : VideosPath, id, key, headers, ct);
        if (grounded && String(raw, "modality") != "video") throw new ProviderRequestException("This Octen operation is not a video.", 404);
        var url = String(raw, grounded ? "output_url" : "video_url");
        VideoOperationStatusResult result;
        switch (String(raw, "status"))
        {
            case "queued" or "running" or "in_progress": result = new VideoOperationPendingResult(); break;
            case "failed": result = new VideoOperationErrorResult { Error = Failure(raw, key, "Octen video generation failed.") }; break;
            case "completed" or "succeeded" when !string.IsNullOrWhiteSpace(url):
                using (var delivery = CreateClient(Assets)) result = await DownloadAsync(delivery, url, String(raw, "output_format"), ct);
                break;
            case "completed" or "succeeded": result = new VideoOperationErrorResult { Error = "Octen completed the operation without a video URL." }; break;
            default: throw new JsonException("Unexpected Octen video status.");
        }
        result.ProviderMetadata = MediaMetadata(raw, key, url);
        result.Response = new() { ModelId = String(raw, "model") ?? (grounded ? GroundedVideo : ""), Timestamp = DateTime.UtcNow, Headers = upstream };
        return result;
    }

    private static async Task<(JsonElement Body, Dictionary<string, string> Headers)> ReadTaskAsync(HttpClient client, string path, string id,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var upstream = await SendAsync(client, HttpMethod.Get, $"{path}/{Uri.EscapeDataString(id)}", null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        CheckNativeError(body, key);
        return (body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    private static string TaskId(JsonElement body, string name) => String(body, name) is { } id && ValidId(id) ? id
        : throw new JsonException($"Octen returned an invalid {name}.");

    private static string? StringFormat(Dictionary<string, JsonElement> body, string name)
        => body.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static Dictionary<string, JsonElement> MediaMetadata(JsonElement body, string key, string? url)
        => NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(body, key, url));
}
