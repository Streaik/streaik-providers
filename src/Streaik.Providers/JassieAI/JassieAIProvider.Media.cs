using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.JassieAI;

internal sealed partial class JassieAIProvider : IImageModelRoutingProvider, IVideoProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Assets = "jassieai-assets";
    private const string Beat = "jassie-beat", MusicPath = "generate-music", VideoPath = "generate-video";
    private const int ImageLimit = 20 * 1024 * 1024, AudioLimit = 32 * 1024 * 1024, VideoLimit = 100 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "n", "size", "mask", "response_format", "output_format", "partial_images", "user" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "speed", "stream", "stream_format", "outputFormat", "response_format", "language", "instructions" };
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt" };
    private sealed record VideoOperation(string Model, string TaskId);

    private static bool IsImageModel(string model) => model is "jassie-pixel-lite" or "jassie-pixel" or "jassie-pixel-x";
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));
    public bool IsSpeechModel(string model) => model == Beat;
    public bool IsTranscriptionModel(string model) => false;

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.ResponseFormat, request.N, request.AdditionalProperties, [], headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var images = new List<string>();
        foreach (var image in request.Images ?? [])
            images.Add(image.ImageUrl ?? throw new ProviderRequestException("JassieAI image references require URLs or data URIs."));
        foreach (var file in request.ImageFiles ?? [])
        {
            await using var stream = file.OpenReadStream();
            images.Add($"data:{file.ContentType};base64,{await BoundedBase64Async(stream, ImageLimit, ct)}");
        }
        return await ImageAsync(request.Model, request.Prompt, request.Size, null, request.N, request.AdditionalProperties, images, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, string? format, int? count,
        IReadOnlyDictionary<string, JsonElement>? options, List<string> images, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (count is > 1) throw new ProviderRequestException("JassieAI returns one image per request.");
        var payload = Read(Id, options, ImageControls);
        Set(payload, "model", model);
        Set(payload, "prompt", prompt);
        if (images.Count > 0) Set<object>(payload, "image", images.Count == 1 ? images[0] : images);
        if (size?.Split('x') is [var w, var h] && int.TryParse(w, CultureInfo.InvariantCulture, out var width)
            && int.TryParse(h, CultureInfo.InvariantCulture, out var height))
        {
            if (!payload.ContainsKey("width")) Set(payload, "width", width);
            if (!payload.ContainsKey("height")) Set(payload, "height", height);
        }
        var key = RequiredKey(credentials, Id);
        using var api = clients.CreateClient(Id);
        var asyncImage = model == "jassie-pixel-x";
        var path = asyncImage ? "/v2/generate-image" : "generate-image";
        var result = await StartJobAsync(api, path, payload, key, headers, ct);
        if (asyncImage) result = await WaitAsync(api, path, result, "succeeded", TimeSpan.FromSeconds(3), key, ct);
        var url = Asset(result, "imageUrl");
        OpenAIImageData image;
        string? mime = null;
        if (format == "url") image = new() { Url = url };
        else
        {
            var (bytes, mediaType) = await DownloadAsync(url, "image/png", ImageLimit, ct);
            mime = mediaType;
            image = new() { B64Json = bytes };
        }
        return new()
        {
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = [image],
            Size = Property(result, "width") is { ValueKind: JsonValueKind.Number } actualWidth
                && Property(result, "height") is { ValueKind: JsonValueKind.Number } actualHeight ? $"{actualWidth}x{actualHeight}" : null,
            OutputFormat = mime switch { "image/png" => "png", "image/jpeg" => "jpeg", "image/webp" => "webp", _ => null },
            AdditionalProperties = Metadata(Id, SafeResult(result, key, url))
        };
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        if (string.IsNullOrWhiteSpace(StringOption(payload, "tags")))
            throw new ProviderRequestException("Jassie Beat requires tags.");
        Set(payload, "model", request.Model);
        if (!payload.ContainsKey("duration")) Set(payload, "duration", 60);
        if (!payload.ContainsKey("lyrics") && !string.IsNullOrWhiteSpace(request.Input)) Set(payload, "lyrics", request.Input);
        var key = RequiredKey(credentials, Id);
        using var api = clients.CreateClient(Id);
        var started = await StartJobAsync(api, MusicPath, payload, key, headers, ct);
        var result = await WaitAsync(api, MusicPath, started, "completed", TimeSpan.FromSeconds(5), key, ct);
        var url = Asset(result, "musicUrl");
        using var assets = clients.CreateClient(Assets);
        var (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, url, "audio/mpeg", AudioLimit, ct);
        var audio = new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count);
        audio.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return new SpeechProviderResponse(audio, Metadata(Id, SafeResult(result, key, url)));
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(payload, "model", request.Model);
        Set(payload, "prompt", request.Prompt);
        if (request.Duration is { } duration && !payload.ContainsKey("duration")) Set(payload, "duration", duration);
        if (request.Resolution is { } resolution && !payload.ContainsKey("resolution")) Set(payload, "resolution", resolution.ToUpperInvariant());
        if (request.AspectRatio is { } ratio && !payload.ContainsKey("aspectRatio")) Set(payload, "aspectRatio", ratio);
        var frames = request.FrameImages?.ToArray() ?? [];
        if (!payload.ContainsKey("firstFrame") && (frames.FirstOrDefault(frame => frame.FrameType == "first_frame")?.Image ?? request.Image) is { } first)
            Set(payload, "firstFrame", VideoInput(first));
        if (!payload.ContainsKey("lastFrame") && frames.FirstOrDefault(frame => frame.FrameType == "last_frame")?.Image is { } last)
            Set(payload, "lastFrame", VideoInput(last));
        if (!payload.ContainsKey("references") && request.InputReferences?.ToArray() is { Length: > 0 } references)
            Set(payload, "references", references.Select(input => new { type = ReferenceType(input), url = VideoInput(input) }).ToArray());

        var key = RequiredKey(credentials, Id);
        using var api = clients.CreateClient(Id);
        var result = await StartJobAsync(api, VideoPath, payload, key, headers, ct);
        return new()
        {
            Operation = JsonSerializer.Serialize(new VideoOperation(request.Model, TaskId(result)), Json),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow },
            ProviderMetadata = Metadata(Id, SafeResult(result, key, String(result, "videoUrl")))
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var reference = JsonSerializer.Deserialize<VideoOperation>(operation, Json) ?? throw new ProviderRequestException("Invalid JassieAI video operation.");
        var key = RequiredKey(credentials, Id);
        using var api = clients.CreateClient(Id);
        var result = await GetJobAsync(api, VideoPath, reference.TaskId, key, ct);
        var status = String(result, "status");
        var response = new HeaderResponseData { ModelId = reference.Model, Timestamp = DateTime.UtcNow };
        var url = String(result, "videoUrl");
        var metadata = Metadata(Id, SafeResult(result, key, url));
        if (status is "failed" or "cancelled" || status == "succeeded" && string.IsNullOrWhiteSpace(url))
            return new VideoOperationErrorResult { Error = status == "succeeded" ? "JassieAI did not return a video URL." : $"JassieAI video job {status}.", Response = response, ProviderMetadata = metadata };
        if (status != "succeeded") return new VideoOperationPendingResult { Response = response, ProviderMetadata = metadata };
        var (bytes, mime) = await DownloadAsync(url!, "video/mp4", VideoLimit, ct);
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", MediaType = mime, Data = bytes }],
            Response = response, ProviderMetadata = metadata };
    }

    private static string VideoInput(VideoFile input) => input is VideoFileUrl url ? url.Url
        : input.Data is { Length: > 0 } data ? $"data:{input.MediaType};base64,{data}" : throw new ProviderRequestException("Invalid JassieAI video reference.");

    private static string ReferenceType(VideoFile input)
    {
        if (input.MediaType?.Split('/')[0] is { } type && type is "image" or "audio" or "video") return type;
        if (input is VideoFileUrl file && Uri.TryCreate(file.Url, UriKind.Absolute, out var url))
            return Path.GetExtension(url.AbsolutePath).ToLowerInvariant() switch
            {
                ".mp3" or ".wav" or ".ogg" or ".m4a" => "audio",
                ".mp4" or ".webm" or ".mov" => "video",
                _ => "image"
            };
        return "image";
    }

    private static Task<JsonElement> StartJobAsync(HttpClient client, string path, Dictionary<string, JsonElement> body, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, path, body, NativeHttp.Bearer(key), headers, Json, ct);

    private static Task<JsonElement> GetJobAsync(HttpClient client, string path, string task, string key, CancellationToken ct)
        => NativeHttp.GetAsync<JsonElement>(client, $"{path}/{Uri.EscapeDataString(task)}", NativeHttp.Bearer(key), ct);

    private static async Task<JsonElement> WaitAsync(HttpClient client, string path, JsonElement result, string complete, TimeSpan interval, string key, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            string? task = null;
            while (true)
            {
                var status = String(result, "status");
                if (status == complete) return result;
                if (status is "failed" or "cancelled" or "canceled")
                    throw new HttpRequestException($"JassieAI generation job {status}.", null, HttpStatusCode.BadGateway);
                if (status is not (null or "pending" or "queued" or "processing" or "running"))
                    throw new JsonException("JassieAI returned an unknown job status.");
                task ??= TaskId(result);
                await Task.Delay(interval, timeout.Token);
                result = await GetJobAsync(client, path, task, key, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new HttpRequestException("JassieAI generation did not finish in time.", null, HttpStatusCode.GatewayTimeout);
        }
    }

    private static string TaskId(JsonElement result) => String(result, "taskId") is { Length: > 0 } task && task is not ("." or "..")
        ? task : throw new JsonException("JassieAI did not return a valid task ID.");
    private static string Asset(JsonElement result, string name) => String(result, name) is { Length: > 0 } url ? url
        : throw new JsonException("JassieAI did not return a media URL.");

    private async Task<(string Data, string Mime)> DownloadAsync(string url, string fallback, int limit, CancellationToken ct)
    {
        using var client = clients.CreateClient(Assets);
        return await PublicMediaDelivery.DownloadAsync(client, url, fallback, limit, ct);
    }
}
