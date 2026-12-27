using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Alibaba;

internal sealed partial class AlibabaProvider
{
    private const int ImageLimit = 25 * 1024 * 1024;
    private const int AudioLimit = 32 * 1024 * 1024;
    private const int VideoLimit = 64 * 1024 * 1024;
    private static bool ImageModel(string model) => model.StartsWith("qwen-image", StringComparison.OrdinalIgnoreCase)
        || model.Equals("wan2.6-t2i", StringComparison.OrdinalIgnoreCase) || model.Equals("wan2.6-image", StringComparison.OrdinalIgnoreCase);
    internal static bool IsVideoModel(string model) => model.StartsWith("wan", StringComparison.OrdinalIgnoreCase) && !ImageModel(model)
        && new[] { "-t2v", "-i2v", "-r2v", "-kf2v", "-s2v", "-vace", "-video" }.Any(suffix => model.Contains(suffix, StringComparison.OrdinalIgnoreCase));
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(ImageModel(model));
    private static bool IsAsr(string model) => model.Equals("qwen3-asr-flash", StringComparison.OrdinalIgnoreCase);
    private static bool IsTts(string model) => model.StartsWith("qwen", StringComparison.OrdinalIgnoreCase) && model.Contains("-tts", StringComparison.OrdinalIgnoreCase);
    public bool IsSpeechModel(string model) => IsTts(model);
    public bool IsTranscriptionModel(string model) => IsAsr(model);

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.ResponseFormat, request.AdditionalProperties, [], false, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var images = new List<string>();
        foreach (var file in request.ImageFiles ?? []) images.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
        foreach (var image in request.Images ?? []) images.Add(image.ImageUrl ?? throw new ProviderRequestException("DashScope requires image URLs or uploads, not file IDs."));
        return await ImageAsync(request.Model, request.Prompt, request.Size, request.N, null, request.AdditionalProperties,
            images, request.Mask is not null || request.MaskFile is not null, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string? prompt, string? size, int? n, string? responseFormat,
        Dictionary<string, JsonElement>? options, List<string> images, bool masked, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt) || n is <= 0) throw new ProviderRequestException("DashScope image generation requires a prompt and a positive image count.");
        var wanImage = model.Equals("wan2.6-image", StringComparison.OrdinalIgnoreCase);
        var qwen3 = model.StartsWith("qwen-image-3.0", StringComparison.OrdinalIgnoreCase);
        var warnings = new List<object>();
        if (masked) warnings.Add(Warning("mask"));
        if (images.Count > 0 && !qwen3 && !wanImage && !model.StartsWith("qwen-image-edit", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add(Warning("files"));
            images.Clear();
        }
        if (qwen3 && images.Count > 3) throw new ProviderRequestException("Qwen Image 3.0 accepts at most three reference images.");
        var (body, input, parameters) = NativeParts(NativeMediaOptions.Read(Id, options,
            Reserved("model", "prompt", "size", "n", "image", "images", "mask", "stream", "response_format", "output_format", "partial_images")));
        MoveAll(body, parameters);
        if (size is not null && size != "auto") NativeMediaOptions.Set(parameters, "size", size.Trim().ToLowerInvariant().Replace('x', '*'));
        if (n.HasValue) NativeMediaOptions.Set(parameters, "n", n.Value);
        else if (model.StartsWith("wan2.6-", StringComparison.OrdinalIgnoreCase)) parameters.TryAdd("n", Element(1));
        if (wanImage && parameters.TryAdd("enable_interleave", Element(images.Count == 0)) && images.Count == 0)
            warnings.Add(new { type = "mode_auto_selected", enable_interleave = true });
        var content = images.Select(image => (object)new { image }).Append(new { text = prompt }).ToArray();
        NativeMediaOptions.Set(input, "messages", new[] { new { role = "user", content } });
        var (raw, _) = await PostAsync(Multimodal, Payload(model, input, parameters), headers, ct);
        var parts = Array(Property(Property(raw, "output"), "choices"))
            .SelectMany(choice => Array(Property(Property(choice, "message"), "content"))).ToArray();
        var urls = Array(Property(Property(raw, "output"), "results")).Concat(parts)
            .Select(part => String(part, "image") ?? String(part, "url")).OfType<string>().ToArray();
        if (urls.Length == 0) throw new JsonException("DashScope returned no images.");
        var data = new List<OpenAIImageData>();
        var remaining = ImageLimit;
        string? outputFormat = null;
        foreach (var url in urls)
        {
            if (responseFormat == "url" && !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
#pragma warning disable CS0618 // Explicit legacy URL mode.
                data.Add(new() { Url = PublicMediaDelivery.RequirePublicHttpsUri(url).AbsoluteUri });
#pragma warning restore CS0618
                continue;
            }
            var (base64, mime) = await ReadAssetAsync(url, "image/png", remaining, ct);
            System.Buffers.Text.Base64.IsValid(base64, out var length);
            remaining -= length;
            outputFormat ??= mime.Split('/')[1] switch { "jpeg" => "jpeg", "webp" => "webp", _ => "png" };
            data.Add(new() { B64Json = base64 });
        }
        var extra = new Dictionary<string, JsonElement> { ["providerMetadata"] = Element(NativeMediaOptions.Metadata(Id, Safe(raw, urls))) };
        if (warnings.Count > 0) extra["warnings"] = Element(warnings);
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = outputFormat, Data = data, AdditionalProperties = extra };
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.N is > 1 || request.ResponseFormat == "url") throw new ProviderRequestException("DashScope image streaming requires one inline image.");
        yield return NativeMediaOptions.CompletedImage(await GenerateImageAsync(request, headers, ct), false);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.N is > 1) throw new ProviderRequestException("DashScope image streaming requires one inline image.");
        yield return NativeMediaOptions.CompletedImage(await EditImageAsync(request, headers, ct), true);
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (body, input, parameters) = NativeParts(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Reserved("model", "task_id")));
        if (body.Remove("wan", out var wan))
            foreach (var (name, value) in Fields(wan, "wan")) parameters[name] = value;
        MoveAll(body, parameters);
        if (parameters.Remove("negative_prompt", out var negative)) input["negative_prompt"] = negative;
        if (request.Prompt is { Length: > 0 } prompt) NativeMediaOptions.Set(input, "prompt", prompt);
        if (request.Image is { } image)
        {
            var value = image is VideoFileUrl { Url: { Length: > 0 } url } ? url : image.Data;
            if (string.IsNullOrWhiteSpace(value)) throw new ProviderRequestException("DashScope video requires reference image data.");
            NativeMediaOptions.Set(input, "img_url", value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || Uri.TryCreate(value, UriKind.Absolute, out _)
                ? value : $"data:{image.MediaType ?? "image/png"};base64,{value}");
        }
        if (request.Resolution is { } resolution) NativeMediaOptions.Set(parameters, "resolution", resolution);
        if (request.Duration is { } duration) NativeMediaOptions.Set(parameters, "duration", duration);
        if (request.Seed is { } seed) NativeMediaOptions.Set(parameters, "seed", seed);
        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(Warning("fps"));
        if (request.N is > 1) warnings.Add(Warning("n"));
        if (request.AspectRatio is not null) warnings.Add(Warning("aspectRatio"));
        if (request.FrameImages?.Any() == true) warnings.Add(Warning("frameImages"));
        if (request.InputReferences?.Any() == true) warnings.Add(Warning("inputReferences"));
        var (raw, upstream) = await PostAsync("api/v1/services/aigc/video-generation/video-synthesis", Payload(request.Model, input, parameters), headers, ct, true);
        var task = String(Property(raw, "output"), "task_id");
        if (!ValidTask(task)) throw new JsonException("DashScope returned no valid task ID.");
        return new() { Operation = task!, Warnings = warnings, ProviderMetadata = NativeMediaOptions.Metadata(Id, Safe(raw)),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = StringHeaders(upstream) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidTask(operation)) throw new ProviderRequestException("Invalid DashScope video task ID.");
        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await MediaHttp.SendAsync(client, HttpMethod.Get, "api/v1/tasks/" + Uri.EscapeDataString(operation), null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var output = Property(raw, "output");
        var video = String(output, "video_url");
        var safe = video is null ? Safe(raw) : Safe(raw, video);
        var metadata = NativeMediaOptions.Metadata(Id, safe);
        var response = new HeaderResponseData { ModelId = String(output, "model") ?? Id, Timestamp = DateTime.UtcNow };
        var status = String(output, "task_status");
        if (status is "PENDING" or "RUNNING" or "QUEUED") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (status != "SUCCEEDED" || video is null) return new VideoOperationErrorResult { ProviderMetadata = metadata, Response = response,
            Error = ProviderErrorText.Sanitize(String(output, "message") ?? String(raw, "message"), [key]) ?? "DashScope video did not complete successfully." };
        var (data, mime) = await ReadAssetAsync(video, "video/mp4", VideoLimit, ct);
        return new VideoOperationCompletedResult { ProviderMetadata = metadata, Response = response, Videos = [new() { Type = "base64", MediaType = mime, Data = data }] };
    }

    private static bool ValidTask(string? id) => id is { Length: > 0 and <= 256 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input) || string.IsNullOrWhiteSpace(request.Voice)) throw new ProviderRequestException("DashScope speech requires text and a voice.");
        var (body, input, parameters) = NativeParts(NativeMediaOptions.Read(Id, request.AdditionalProperties,
            Reserved("model", "text", "voice", "instructions", "speed", "response_format", "stream_format", "stream")));
        MoveAll(body, input);
        NativeMediaOptions.Set(input, "text", request.Input);
        NativeMediaOptions.Set(input, "voice", request.Voice);
        if (request.Instructions is { Length: > 0 } instructions) NativeMediaOptions.Set(input, "instructions", instructions);
        var payload = Payload(request.Model, input, parameters);
        var (raw, upstream) = await PostAsync(Multimodal, payload, headers, ct);
        var audio = Property(Property(raw, "output"), "audio");
        var source = String(audio, "data") ?? String(audio, "url") ?? throw new JsonException("DashScope returned no speech audio.");
        var (data, mime) = await ReadAssetAsync(source, "audio/wav", AudioLimit, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(data));
        content.Headers.ContentType = new(mime);
        var safe = Safe(raw, source);
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, safe))
            { RequestBody = Safe(JsonSerializer.SerializeToElement(payload, Json)), ResponseBody = safe, ResponseHeaders = StringHeaders(upstream), Usage = MediaHttp.NativeUsage(safe) };
    }

    // DashScope returns a completed clip; the existing gateway provides chunk/SSE framing.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsAsr(model)) throw new ProviderRequestException("DashScope transcription supports qwen3-asr-flash.", 422);
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mediaType, out var type) || type.MediaType is not { } mime
            || !(mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || mime == "application/octet-stream"))
            throw new ProviderRequestException("DashScope transcription requires audio.", 415);
        var bytes = await ReadAudioAsync(audio, ct);
        var payload = NativeMediaOptions.Read(Id, options, Reserved("model", "messages", "stream", "file", "response_format"));
        var asr = Take(payload, "asr_options");
        if (payload.Remove("language", out var hint)) asr["language"] = hint;
        if (payload.Remove("enable_itn", out var itn)) asr["enable_itn"] = itn;
        if (language is not null) NativeMediaOptions.Set(asr, "language", language);
        if (asr.Count > 0) NativeMediaOptions.Set(payload, "asr_options", asr);
        NativeMediaOptions.Set(payload, "messages", new[] { new { role = "user", content = new[]
            { new { type = "input_audio", input_audio = new { data = $"data:{mime};base64,{Convert.ToBase64String(bytes)}" } } } } });
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "stream", false);
        var (raw, upstream) = await PostAsync(Compatible + "chat/completions", payload, headers, ct);
        var safe = Safe(raw);
        var message = Property(Array(Property(safe, "choices")).FirstOrDefault(), "message");
        var annotations = Array(Property(message, "annotations")).FirstOrDefault();
        var seconds = Property(Property(safe, "usage"), "seconds");
        return new() { Text = String(message, "content") ?? throw new JsonException("DashScope returned no transcript."),
            Language = String(annotations, "language") ?? language, DurationInSeconds = seconds.ValueKind == JsonValueKind.Number ? seconds.GetSingle() : null,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe), Response = new() { ModelId = model,
            Timestamp = DateTime.UtcNow, Headers = StringHeaders(upstream) } };
    }

    private static async Task<byte[]> ReadAudioAsync(Stream audio, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await audio.ReadAsync(chunk, ct)) != 0)
        {
            if (buffer.Length + read > AudioLimit) throw new ProviderRequestException("DashScope audio exceeds the upload limit.", 413);
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == 0) throw new ProviderRequestException("DashScope requires nonempty audio.");
        return buffer.ToArray();
    }

    private async Task<(string Data, string Mime)> ReadAssetAsync(string asset, string fallback, int limit, CancellationToken ct)
    {
        if (asset.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            using var delivery = CreateClient(Assets);
            var downloaded = await PublicMediaDelivery.DownloadAsync(delivery, asset, fallback, limit, ct);
            if (downloaded.Data.Length == 0 || !downloaded.Mime.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase))
                throw new JsonException("DashScope returned an unexpected media type or empty asset.");
            return downloaded;
        }
        var mime = fallback;
        if (asset.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = asset.IndexOf(',');
            if (comma is < 13 or > 80 || !asset[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw new JsonException("Invalid DashScope data URL.");
            mime = asset[5..(comma - 7)];
            asset = asset[(comma + 1)..];
        }
        if (!mime.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase)
            || !System.Buffers.Text.Base64.IsValid(asset, out var length) || length == 0 || length > limit)
            throw new JsonException("DashScope returned invalid or oversized inline media.");
        return (asset, mime);
    }

    private static (Dictionary<string, JsonElement> Body, Dictionary<string, JsonElement> Input, Dictionary<string, JsonElement> Parameters)
        NativeParts(Dictionary<string, JsonElement> body) => (body, Take(body, "input"), Take(body, "parameters"));
    private static Dictionary<string, JsonElement> Take(Dictionary<string, JsonElement> source, string field)
        => source.Remove(field, out var value) ? Fields(value, field) : new(StringComparer.Ordinal);
    private static Dictionary<string, JsonElement> Fields(JsonElement value, string field)
        => value.ValueKind == JsonValueKind.Object ? value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value)
            : throw new ProviderRequestException($"DashScope {field} must be an object.");
    private static void MoveAll(Dictionary<string, JsonElement> source, Dictionary<string, JsonElement> target)
    {
        foreach (var (name, value) in source) target.TryAdd(name, value);
    }
    private static object Payload(string model, Dictionary<string, JsonElement> input, Dictionary<string, JsonElement> parameters)
        => new { model, input, parameters = parameters.Count == 0 ? null : parameters };
    private static object Warning(string feature) => new { type = "unsupported", feature };
}
