using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.OnlyPixAI;

internal sealed partial class OnlyPixAIProvider : IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider,
    IStreamingSpeechProvider, IChatAudioRoutingProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "prompt", "n", "size", "quality", "background", "moderation", "output_format", "output_compression",
        "image", "images", "mask", "stream", "partial_images", "response_format" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "text", "input", "voice", "speed", "response_format", "instructions", "stream_format", "stream", "language" };
    private static readonly HashSet<string> VideoControls = new(NativeVideoMedia.Controls, StringComparer.OrdinalIgnoreCase)
    { "prompt", "image", "resolution", "duration", "seed", "operation", "task_id", "status" };
    private static readonly HashSet<string> NoControls = new(StringComparer.OrdinalIgnoreCase);
    private const int ImageLimit = 20 * 1024 * 1024;
    private const int VideoLimit = 50 * 1024 * 1024;

    public bool IsSpeechModel(string model) => model.StartsWith("audio/minimax-speech", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => false;

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));

    private static bool IsImageModel(string model) => model.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("images/", StringComparison.OrdinalIgnoreCase);

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.N, request.Size, request.Quality, request.Background, request.Moderation,
            request.OutputFormat, request.OutputCompression, null, null, request.ResponseFormat == "url" && request.Stream != true,
            request.AdditionalProperties, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if ((request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) != 1)
            throw new ProviderRequestException("OnlyPixAI image editing requires exactly one image.");
        var image = request.ImageFiles is [var file] ? await CompatibleImageGeneration.DataImageAsync(file, ct) : ImageReference(request.Images![0]);
        var mask = request.MaskFile is { } upload ? await CompatibleImageGeneration.DataImageAsync(upload, ct)
            : request.Mask is { } reference ? ImageReference(reference) : null;
        return await ImageAsync(request.Model, request.Prompt, request.N, request.Size, request.Quality, request.Background, request.Moderation,
            request.OutputFormat, request.OutputCompression, image, mask, false, request.AdditionalProperties, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.Stream = true;
        return CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static string ImageReference(OpenAIImageReference reference)
        => reference.FileId is null && reference.ImageUrl is { Length: > 0 } url ? url
            : throw new ProviderRequestException("OnlyPixAI image editing requires an image URL or inline data, not a file ID.", 422);

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, int? count, string? size, string? quality,
        string? background, string? moderation, string? format, int? compression, string? image, string? mask, bool returnUrls,
        Dictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt) || count is < 1 or > 10)
            throw new ProviderRequestException("OnlyPixAI requires an image prompt and accepts 1–10 images.");
        var body = Read(Id, options, ImageControls);
        Set(body, "model", model); Set(body, "prompt", prompt);
        SetIfSupplied(body, "n", count); SetIfSupplied(body, "size", size); SetIfSupplied(body, "quality", quality);
        SetIfSupplied(body, "background", background); SetIfSupplied(body, "moderation", moderation); SetIfSupplied(body, "output_format", format);
        SetIfSupplied(body, "output_compression", compression); SetIfSupplied(body, "image", image); SetIfSupplied(body, "mask", mask);
        var key = ApiKey();
        using var api = CreateClient();
        using var delivery = CreateClient(Assets);
        var raw = await MediaJsonAsync(api, HttpMethod.Post, image is null ? "v1/images/generations" : "v1/images/edits", key, body, headers, ct);
        var rows = Array(Property(raw, "images")).ToArray();
        if (rows.Length is < 1 or > 10) throw new JsonException("OnlyPixAI did not return a valid images array.");
        var resources = rows.Select(row => String(row, "url") ?? String(row, "b64_json")
            ?? throw new JsonException("OnlyPixAI returned an image without content.")).ToArray();
        var imageType = String(raw, "output_format") ?? format ?? "png";
        var result = new OpenAIImagesResponse { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = imageType,
            Data = [], Background = background, Quality = quality, Size = size };
        var usage = Property(raw, "usage");
        if (usage.ValueKind != JsonValueKind.Object) usage = raw;
        var input = ProviderModelJson.ReadInt32(usage, "input_tokens") ?? ProviderModelJson.ReadInt32(usage, "inputTokens");
        var output = ProviderModelJson.ReadInt32(usage, "output_tokens") ?? ProviderModelJson.ReadInt32(usage, "outputTokens");
        var total = ProviderModelJson.ReadInt32(usage, "total_tokens") ?? ProviderModelJson.ReadInt32(usage, "totalTokens");
        if (input is not null || output is not null || total is not null)
            result.Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = total ?? (input ?? 0) + (output ?? 0) };
        var remaining = ImageLimit;
        foreach (var (row, resource) in rows.Zip(resources))
        {
            var data = new OpenAIImageData { RevisedPrompt = String(row, "revised_prompt") };
#pragma warning disable CS0618 // The existing OpenAI image contract allows URLs when explicitly requested.
            if (returnUrls && IsHttps(resource)) data.Url = resource;
            else
#pragma warning restore CS0618
            {
                var (inline, mime) = await InlineAsync(delivery, resource, imageType is "jpg" or "jpeg" ? "image/jpeg" : imageType == "webp" ? "image/webp" : "image/png", remaining, ct);
                data.B64Json = inline;
                remaining -= Base64Length(inline);
                result.OutputFormat = mime[6..];
            }
            result.Data.Add(data);
        }
        result.AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(Id, SafeMediaResult(raw, key, resources)), Json) };
        return result;
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct); // The upstream job delivers a complete asset; the gateway frames it.

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("OnlyPixAI speech requires text.");
        var body = Read(Id, request.AdditionalProperties, SpeechControls);
        var options = Read(Id, request.AdditionalProperties, NoControls);
        var voice = TakeObject(body, "voice_setting");
        var audio = TakeObject(body, "audio_setting");
        SetIfSupplied(voice, "voice_id", request.Voice); SetIfSupplied(voice, "speed", request.Speed); SetIfSupplied(audio, "format", request.ResponseFormat);
        Set(body, "model", request.Model); Set(body, "text", request.Input);
        if (options.TryGetValue("language", out var language)) body.TryAdd("language_boost", language);
        if (voice.Count > 0) Set(body, "voice_setting", voice);
        if (audio.Count > 0) Set(body, "audio_setting", audio);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var key = ApiKey();
        using var api = CreateClient();
        try
        {
            var created = await MediaJsonAsync(api, HttpMethod.Post, "v1/audio/speech", key, body, headers, deadline.Token);
            var task = TaskId(created);
            while (true)
            {
                var raw = await MediaJsonAsync(api, HttpMethod.Get, "v1/audio/speech/" + Uri.EscapeDataString(task), key, null, headers, deadline.Token);
                var status = Status(raw);
                if (Failed(status)) throw new IOException("OnlyPixAI speech generation failed.");
                if (status == "SUCCEED")
                {
                    var data = Property(raw, "data");
                    var url = String(raw, "audio_url") ?? String(data, "audio_url") ?? throw new JsonException("OnlyPixAI returned no speech asset.");
                    var format = String(raw, "audio_type") ?? String(data, "audio_type") ?? request.ResponseFormat;
                    var fallback = format?.ToLowerInvariant() switch { "wav" or "audio/wav" => "audio/wav", "ogg" or "opus" or "audio/ogg" => "audio/ogg",
                        "flac" or "audio/flac" => "audio/flac", "aac" or "audio/aac" => "audio/aac", "pcm" => "audio/pcm", _ => "audio/mpeg" };
                    using var delivery = CreateClient(Assets);
                    var (base64, mime) = await InlineAsync(delivery, url, fallback, 24 * 1024 * 1024, deadline.Token);
                    var content = new ByteArrayContent(Convert.FromBase64String(base64));
                    content.Headers.ContentType = new MediaTypeHeaderValue(mime);
                    return new SpeechProviderResponse(content, Metadata(Id, new { task_id = task, status, create = SafeResult(created, key), poll = SafeMediaResult(raw, key, [url]) }));
                }
                await Task.Delay(TimeSpan.FromSeconds(5), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new ProviderRequestException("OnlyPixAI speech job timed out.", 504); }
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ReadScoped(Id, request.ProviderOptions, VideoControls);
        var input = TakeObject(body, "input");
        var parameters = TakeObject(body, "parameters");
        if (!string.IsNullOrWhiteSpace(request.Prompt)) Set(input, "prompt", request.Prompt);
        if (request.Image is { } image) Set(input, "img_url", NativeVideoMedia.Input(image, "image", allowInline: true));
        SetIfSupplied(parameters, "size", request.Resolution); SetIfSupplied(parameters, "duration", request.Duration); SetIfSupplied(parameters, "seed", request.Seed);
        var prompt = input.GetValueOrDefault("prompt") is { ValueKind: JsonValueKind.String } text && !string.IsNullOrWhiteSpace(text.GetString());
        var picture = input.GetValueOrDefault("img_url") is { ValueKind: JsonValueKind.String } url && !string.IsNullOrWhiteSpace(url.GetString());
        var references = input.GetValueOrDefault("reference_urls") is { ValueKind: JsonValueKind.Array } urls && urls.GetArrayLength() > 0;
        if (!(prompt || picture || references) || request.Model.Contains("-t2v", StringComparison.OrdinalIgnoreCase) && !prompt
            || request.Model.Contains("-i2v", StringComparison.OrdinalIgnoreCase) && !picture
            || request.Model.Contains("-v2v", StringComparison.OrdinalIgnoreCase) && !(prompt && references))
            throw new ProviderRequestException("OnlyPixAI video input does not match the selected model.");
        Set(body, "model", request.Model); Set(body, "input", input);
        if (parameters.Count > 0) Set(body, "parameters", parameters);
        using var api = CreateClient();
        var key = ApiKey();
        var raw = await MediaJsonAsync(api, HttpMethod.Post, "v1/video/generations", key, body, headers, ct);
        var task = TaskId(raw);
        return new() { Operation = task, ProviderMetadata = Metadata(Id, SafeResult(raw, key)),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid OnlyPixAI operation.");
        using var api = CreateClient();
        var key = ApiKey();
        var raw = await MediaJsonAsync(api, HttpMethod.Get, "v1/video/generations/" + Uri.EscapeDataString(operation), key, null, headers, ct);
        var status = Status(raw);
        var response = new HeaderResponseData { Timestamp = DateTime.UtcNow };
        if (Failed(status)) return new VideoOperationErrorResult { Error = "OnlyPixAI video generation failed.", ProviderMetadata = Metadata(Id, SafeResult(raw, key)), Response = response };
        if (status != "SUCCEED") return new VideoOperationPendingResult { ProviderMetadata = Metadata(Id, SafeResult(raw, key)), Response = response };

        var urls = new List<(string Url, string? Type)>();
        if (String(raw, "video_url") is { Length: > 0 } direct) urls.Add((direct, String(raw, "video_type")));
        foreach (var row in Array(Property(raw, "videos")))
            if ((String(row, "video_url") ?? String(row, "url")) is { Length: > 0 } url) urls.Add((url, String(row, "video_type")));
        if (urls.Count is < 1 or > 10) throw new JsonException("OnlyPixAI returned no valid video deliveries.");
        using var delivery = CreateClient(Assets);
        List<VideoOperationVideoData> videos = [];
        var remaining = VideoLimit;
        foreach (var (url, type) in urls.DistinctBy(asset => asset.Url))
        {
            var fallback = type?.ToLowerInvariant() switch { "webm" or "video/webm" => "video/webm", "mov" or "video/quicktime" => "video/quicktime", _ => "video/mp4" };
            var (data, mime) = await InlineAsync(delivery, url, fallback, remaining, ct);
            remaining -= Base64Length(data);
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = Metadata(Id, SafeMediaResult(raw, key, urls.Select(asset => asset.Url))), Response = response };
    }

    private static void SetIfSupplied<T>(Dictionary<string, JsonElement> body, string field, T value)
    {
        if (value is not null) Set(body, field, value);
    }

    private static Dictionary<string, JsonElement> TakeObject(Dictionary<string, JsonElement> body, string field)
    {
        if (!body.Remove(field, out var value)) return new(StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"OnlyPixAI {field} must be a JSON object.");
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject()) values[property.Name] = property.Value;
        return values;
    }

    private static string TaskId(JsonElement body)
    {
        var value = Property(body, "task_id");
        var id = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : String(body, "task_id");
        return NativeVideoMedia.ValidId(id) ? id! : throw new JsonException("OnlyPixAI returned no valid task ID.");
    }

    private static string Status(JsonElement body) => String(body, "status")?.ToUpperInvariant() ?? "UNKNOWN";
    private static bool Failed(string status) => status is "FAILED" or "CANCELED" or "CANCELLED" or "ERROR";
    private static bool IsHttps(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0;
    private static int Base64Length(string data) => data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);

    private static async Task<(string Data, string Mime)> InlineAsync(HttpClient client, string resource, string fallback, int limit, CancellationToken ct)
    {
        if (limit <= 0) throw new ProviderRequestException("OnlyPixAI media exceeds the inline size limit.", 413);
        if (IsHttps(resource)) return await PublicMediaDelivery.DownloadAsync(client, resource, fallback, limit, ct);
        var comma = resource.IndexOf(',');
        var mime = fallback;
        if (resource.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            if (comma < 13 || !resource.AsSpan(5, comma - 5).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new JsonException("OnlyPixAI returned an invalid media data URL.");
            mime = resource[5..(comma - 7)];
            resource = resource[(comma + 1)..];
        }
        if (!mime.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase)
            || !MediaTypeHeaderValue.TryParse(mime, out _) || !System.Buffers.Text.Base64.IsValid(resource, out var length) || length == 0)
            throw new JsonException("OnlyPixAI returned invalid inline media.");
        if (length > limit) throw new ProviderRequestException("OnlyPixAI media exceeds the inline size limit.", 413);
        return (resource, mime);
    }

    private static async Task<JsonElement> MediaJsonAsync(HttpClient client, HttpMethod method, string path, string key,
        Dictionary<string, JsonElement>? body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var response = await SendAsync(client, method, path, body is null ? null : JsonContent.Create(body, options: Json), "Bearer", key, headers, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }
}
