using System.Buffers.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ZaiProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "partial_images", "n", "response_format", "output_format", "output_compression", "background", "user" };
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "stream", "n", "seed" };

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(model is "glm-image" or "cogview-4-250304");
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == "glm-asr-2512";
    internal static bool IsVideoModel(string model) => model is "cogvideox-3" or "viduq1-text" or "viduq1-image" or "vidu2-image"
        or "viduq1-start-end" or "vidu2-start-end" or "vidu2-reference";

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!await IsImageModelAsync(request.Model, ct)) throw new ProviderRequestException("Unknown Z.AI image model.", 422);
        if (string.IsNullOrWhiteSpace(request.Prompt) || request.N is not (null or 1))
            throw new ProviderRequestException("Z.AI requires a prompt and generates one image at a time.", 422);
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "prompt", request.Prompt);
        if (request.Size is { Length: > 0 } size && size != "auto") NativeMediaOptions.Set(fields, "size", size);
        if (request.Quality is "hd" or "standard" || request.Quality is { Length: > 0 } quality && quality != "auto" && !fields.ContainsKey("quality"))
            NativeMediaOptions.Set(fields, "quality", request.Quality switch { "high" => "hd", "low" or "medium" => "standard", _ => request.Quality });
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, Paas + "images/generations", fields, Bearer(key), headers, Json, ct);
        if (ErrorMessage(raw, key) is { } error) throw ZaiUpstreamError(error);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, "png", wrapProviderMetadata: true);
        var metadata = result.AdditionalProperties!["providerMetadata"].GetProperty(Id);
        result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id,
            new { raw = metadata, headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders) }), Json);
        if (request.ResponseFormat != "url" || request.Stream == true)
        {
            using var delivery = CreateClient(Assets);
            using var timeout = AssetTimeout(ct);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, timeout.Token);
        }
        else
        {
            foreach (var item in Array(Property(raw, "data")))
                if (String(item, "url") is { } url) PublicMediaDelivery.RequirePublicHttpsUri(url);
        }
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw NoImageEditing();

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.Stream = true;
        return CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw NoImageEditing();

    private static ProviderRequestException NoImageEditing() => new("Z.AI image models support text-to-image generation, not image editing.", 422);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsVideoModel(request.Model)) throw new ProviderRequestException("Unknown Z.AI video model.", 422);
        if (request.N is not (null or 1) || request.Seed is not null)
            throw new ProviderRequestException("Z.AI video generation supports one output and does not accept a common seed.", 422);
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        NativeMediaOptions.Set(fields, "model", request.Model);
        if (!string.IsNullOrWhiteSpace(request.Prompt)) NativeMediaOptions.Set(fields, "prompt", request.Prompt);
        if (request.Duration is { } duration) NativeMediaOptions.Set(fields, "duration", duration);
        if (request.Resolution is { Length: > 0 } size) NativeMediaOptions.Set(fields, "size", size);
        if (request.Fps is { } fps) NativeMediaOptions.Set(fields, "fps", fps);
        if (request.GenerateAudio is { } audio) NativeMediaOptions.Set(fields, "with_audio", audio);
        if (request.AspectRatio is { Length: > 0 } ratio && request.Model is "viduq1-text" or "vidu2-reference")
            NativeMediaOptions.Set(fields, "aspect_ratio", ratio);

        var frames = request.FrameImages?.ToArray() ?? [];
        var references = request.InputReferences?.ToArray() ?? [];
        var image = request.Image;
        if ((frames.Length > 0 ? 1 : 0) + (references.Length > 0 ? 1 : 0) + (image is not null ? 1 : 0) > 1)
            throw new ProviderRequestException("Supply only one of image, frameImages, or inputReferences for Z.AI.", 422);
        var input = request.Model switch
        {
            "cogvideox-3" when references.Length == 0 => image is null ? FrameUrls(frames, allowEmpty: true) : new[] { VideoImageUrl(image) },
            "viduq1-text" when frames.Length == 0 && references.Length == 0 && image is null => (object?)null,
            "viduq1-image" or "vidu2-image" when frames.Length == 0 && references.Length == 0 && image is not null => VideoImageUrl(image),
            "viduq1-start-end" or "vidu2-start-end" when image is null && references.Length == 0 => FrameUrls(frames, allowEmpty: false),
            "vidu2-reference" when image is null && frames.Length == 0 && references.Length is >= 1 and <= 3 => references.Select(VideoImageUrl).ToArray(),
            _ => throw new ProviderRequestException("The supplied images do not match this Z.AI video model's input mode.", 422)
        };
        if (input is not null && input is not string[] { Length: 0 }) NativeMediaOptions.Set(fields, "image_url", input);
        if (string.IsNullOrWhiteSpace(request.Prompt) && !fields.ContainsKey("image_url"))
            throw new ProviderRequestException("Z.AI video generation requires a prompt or image input.", 422);

        var key = ApiKey();
        using var client = CreateClient();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, Paas + "videos/generations", fields, Bearer(key), headers, Json, ct);
        if (ErrorMessage(raw, key) is { } error) throw ZaiUpstreamError(error);
        var id = String(raw, "id");
        if (!ValidVideoId(id)) throw new JsonException("Z.AI returned an invalid video job ID.");
        return new() { Operation = id!, ProviderMetadata = MediaMetadata(raw, key), Response = new() { ModelId = request.Model,
            Timestamp = DateTime.UtcNow, Headers = ToWireHeaders(responseHeaders) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidVideoId(operation)) throw new ProviderRequestException("Invalid Z.AI video job ID.");
        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Get, Paas + "async-result/" + Uri.EscapeDataString(operation), null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        if (String(raw, "id") is { } id && id != operation) throw new JsonException("Z.AI returned a different video job.");
        var urls = Array(Property(raw, "video_result")).Select(item => String(item, "url")).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var status = String(raw, "task_status")?.ToUpperInvariant();
        var error = ErrorMessage(raw, key);
        VideoOperationStatusResult result;
        if (error is not null || status is "FAIL" or "FAILED")
            result = new VideoOperationErrorResult { Error = error ?? "Z.AI video generation failed." };
        else if (status == "SUCCESS")
        {
            if (urls.Length is 0 or > 4) throw new JsonException("Z.AI returned an unexpected number of videos.");
            using var timeout = AssetTimeout(ct);
            using var delivery = CreateClient(Assets);
            var remaining = AssetLimit;
            var files = new List<VideoOperationVideoData>();
            foreach (var url in urls)
            {
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "video/mp4", remaining, timeout.Token);
                remaining -= data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
                files.Add(new() { Type = "base64", Data = data, MediaType = mime });
            }
            result = new VideoOperationCompletedResult { Videos = files };
        }
        else if (status is "PROCESSING" or "PENDING") result = new VideoOperationPendingResult();
        else throw new JsonException("Z.AI returned an unknown video job status.");
        result.ProviderMetadata = MediaMetadata(raw, key, urls);
        result.Response = new() { ModelId = String(raw, "model") ?? "", Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        return result;
    }

    private static bool ValidVideoId(string? value) => value is { Length: > 0 and <= 256 }
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    private static string[] FrameUrls(IEnumerable<VideoFrameImage> frames, bool allowEmpty)
    {
        VideoFile? first = null, last = null;
        foreach (var frame in frames)
        {
            if (frame?.Image is not { } image) throw new ProviderRequestException("A Z.AI video frame needs an image.", 422);
            switch (frame.FrameType)
            {
                case "first_frame" or "firstFrame" or "first" when first is null: first = image; break;
                case "last_frame" or "lastFrame" or "last" when last is null: last = image; break;
                default: throw new ProviderRequestException("Z.AI supports at most one first frame and one last frame.", 422);
            }
        }
        if (first is not null) return last is null ? [VideoImageUrl(first)] : [VideoImageUrl(first), VideoImageUrl(last)];
        if (allowEmpty && last is null) return [];
        throw new ProviderRequestException("Z.AI requires a first frame before a last frame.", 422);
    }

    private static string VideoImageUrl(VideoFile file)
    {
        var data = file is VideoFileUrl url ? url.Url : file.Data;
        if (Uri.TryCreate(data, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0) return data!;
        if (string.IsNullOrWhiteSpace(data) || data.Length > AssetLimit * 4L / 3 + 256)
            throw new ProviderRequestException("Missing or oversized Z.AI reference image.", 422);
        if (!data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) data = $"data:{file.MediaType};base64,{data}";
        var comma = data.IndexOf(',');
        if (comma is < 18 or > 128 || !data.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || !data.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
            || comma == data.Length - 1 || !Base64.IsValid(data.AsSpan(comma + 1)))
            throw new ProviderRequestException("Invalid Z.AI reference image.", 422);
        return data;
    }

    private static Dictionary<string, JsonElement> MediaMetadata(JsonElement raw, string key, params string[] urls)
    {
        raw = NativeMediaOptions.SafeResult(raw, key);
        foreach (var url in urls) raw = NativeMediaOptions.SafeResult(raw, key, url);
        return NativeMediaOptions.Metadata(Id, new { raw });
    }

    private static Dictionary<string, string> ToWireHeaders(Dictionary<string, string?> headers) => NativeHttp.SafeResponseMetadataHeaders(headers)
        .Where(entry => entry.Value is not null).ToDictionary(entry => entry.Key, entry => entry.Value!);

    private static CancellationTokenSource AssetTimeout(CancellationToken ct)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        return timeout;
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(AsrModel(model), audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(AsrModel(model), request, headers, ct, bracketArrays: true);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        AsrModel(request.Model);
        return transcription.StreamAsync(request, headers, ct);
    }

    private string AsrModel(string model) => IsTranscriptionModel(model) ? model
        : throw new ProviderRequestException("Unknown Z.AI transcription model.", 422);
}
