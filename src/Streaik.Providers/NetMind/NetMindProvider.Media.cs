using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.NetMind;

internal sealed partial class NetMindProvider : IImageModelRoutingProvider, IStreamingImagesProvider, IStreamingSpeechProvider, IVideoProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "images", "image", "files", "mask", "stream", "partial_images" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "stream", "stream_format" };

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => await ResolveModelTypeAsync(model, ct) == "image";

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var assets = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, assets, Id, ApiKey(), request, headers, ct);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditAsync(request, false, headers, ct);

    internal Task<OpenAIImagesResponse> EditPrimitiveImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditAsync(request, (request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) == 1 && request.Mask is null && request.MaskFile is null, headers, ct);

    private async Task<OpenAIImagesResponse> EditAsync(OpenAIImageEditRequest request, bool variation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if ((request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) == 0)
            throw new ProviderRequestException("NetMind requires an image for editing.");
        if (request.Mask is not null && request.MaskFile is not null) throw new ProviderRequestException("Supply at most one mask.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls, legacyMetadata: true);
        var outputFormat = options.GetValueOrDefault("output_format") is { ValueKind: JsonValueKind.String } format ? format.GetString() : null;
        var explicitUrl = options.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } responseFormat
            && responseFormat.GetString() == "url" && request.Stream != true;
        NativeMediaOptions.Set(options, "model", request.Model);
        NativeMediaOptions.Set(options, "response_format", explicitUrl ? "url" : "b64_json");
        if (request.N is { } count) NativeMediaOptions.Set(options, "n", count);
        if (request.Size is { } size) NativeMediaOptions.Set(options, "size", size);
        if (!variation) NativeMediaOptions.Set(options, "prompt", request.Prompt);
        using var form = new MultipartFormDataContent();
        AddNativeFields(form, options);
        foreach (var upload in request.ImageFiles ?? []) AddFile(form, "image", upload);
        foreach (var image in request.Images ?? []) AddDataImage(form, "image", image.ImageUrl);
        if (request.MaskFile is { } uploadMask) AddFile(form, "mask", uploadMask);
        if (request.Mask is { } mask) AddDataImage(form, "mask", mask.ImageUrl);

        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, variation ? "images/variations" : "images/edits", form, "Bearer", key, headers, ct);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var result = CompatibleImageGeneration.ReadResult(body, Id, outputFormat ?? "png", wrapProviderMetadata: true);
        if (!explicitUrl)
        {
            using var assets = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(assets, result, ct);
        }
        return result;
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), edit: true, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("NetMind requires speech input.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        NativeMediaOptions.Set(options, "model", request.Model);
        NativeMediaOptions.Set(options, "input", request.Input);
        if (request.Voice is { } voice) NativeMediaOptions.Set(options, "voice", voice);
        if (request.ResponseFormat is { } format) NativeMediaOptions.Set(options, "response_format", format);
        if (request.Speed is { } speed) NativeMediaOptions.Set(options, "speed", speed);
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(options, "instructions", instructions);
        using var form = new MultipartFormDataContent();
        AddNativeFields(form, options);
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "audio/speech", form, "Bearer", ApiKey(), headers, ct);
        var type = response.Content.Headers.ContentType?.MediaType;
        var formatOption = options.GetValueOrDefault("response_format");
        if (type is null or "application/octet-stream") response.Content.Headers.ContentType = new(SpeechWire.Format(
            formatOption.ValueKind == JsonValueKind.String ? formatOption.GetString() : null) switch
        {
            "wav" or "wave" => "audio/wav", "opus" => "audio/opus", "aac" => "audio/aac", "flac" => "audio/flac", "pcm" => "audio/pcm", _ => "audio/mpeg"
        });
        else if (!type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new JsonException("NetMind did not return audio.");
        return HttpSpeechMedia.Speech(Id, response);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct); // NetMind sends binary audio; the gateway supplies event framing.

    private static void AddNativeFields(MultipartFormDataContent form, Dictionary<string, JsonElement> fields)
    {
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("NetMind requires a video prompt.");
        var config = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, NativeVideoMedia.Controls);
        NativeMediaOptions.Set(config, "prompt", request.Prompt);
        if (request.Duration is { } duration) NativeVideoMedia.Default(config, "duration", duration);
        if (request.Resolution is { } resolution) NativeVideoMedia.Default(config, "resolution", resolution);
        if (request.AspectRatio is { } ratio) NativeVideoMedia.Default(config, "aspect_ratio", ratio);
        if (request.Fps is { } fps) NativeVideoMedia.Default(config, "fps", fps);
        if (request.Seed is { } seed) NativeVideoMedia.Default(config, "seed", seed);
        if (request.N is { } count) NativeMediaOptions.Set(config, "n", count);
        if (request.Image is { } image) NativeMediaOptions.Set(config, "image", image is VideoFileUrl url ? url.Url : image.Data);
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "/v1/generation", JsonContent.Create(new { model = request.Model, config }, options: Json), "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var job = Find(body, "id", "generation_id", "task_id", "job_id");
        if (!NativeVideoMedia.ValidId(job)) throw new JsonException("NetMind returned no valid video job ID.");
        return new() { Operation = job!, Warnings = [], ProviderMetadata = NativeMediaOptions.Metadata(Id,
            new { generationId = job, status = Find(body, "status", "state") ?? "pending", generation = NativeMediaOptions.SafeResult(body, key) }),
            Response = new() { ModelId = Id + "/" + request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid NetMind video job ID.");
        var path = "/v1/generation/" + Uri.EscapeDataString(operation);
        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var status = Find(body, "status", "state")?.ToLowerInvariant();
        var root = Property(body, "data").ValueKind == JsonValueKind.Object ? Property(body, "data") : body;
        var urls = Array(Property(Property(root, "result"), "data")).Select(item => String(item, "url")).OfType<string>().Distinct().ToArray();
        var metadata = NativeMediaOptions.Metadata(Id, new { generationId = operation, status, generation = NativeMediaOptions.SafeMediaResult(body, key, urls) });
        HeaderResponseData response = new() { Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream),
            ModelId = Find(body, "model", "model_id") is { } model ? Id + "/" + model : Id };
        if (status is "failed" or "error" or "canceled" or "cancelled")
            return new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(body, key, $"NetMind video job {status}."), ProviderMetadata = metadata, Response = response };
        if (status is not ("success" or "succeeded" or "completed" or "done"))
            return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (urls.Length == 0) throw new JsonException("NetMind completed a video job without any output URLs.");

        using var assets = CreateClient(Assets);
        var remaining = NativeVideoMedia.InlineLimit;
        var videos = new List<VideoOperationVideoData>();
        foreach (var url in urls)
        {
            if (remaining <= 0) throw new ProviderRequestException("NetMind video output exceeds the inline size limit.", 413);
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, "video/mp4", remaining, ct);
            if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new JsonException("NetMind did not return video.");
            remaining -= data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        // A cleanup failure should not discard already downloaded output.
        try { using var cleanup = await SendAsync(client, HttpMethod.Delete, path, null, "Bearer", key, headers, ct); }
        catch (HttpRequestException) when (!ct.IsCancellationRequested) { }
        return new VideoOperationCompletedResult { Videos = videos, Warnings = [], ProviderMetadata = metadata, Response = response };
    }

    private static string? Find(JsonElement body, params string[] keys)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        foreach (var key in keys)
            if (Property(body, key) is { ValueKind: JsonValueKind.String or JsonValueKind.Number } value) return value.ToString();
        foreach (var field in body.EnumerateObject())
            if (Find(field.Value, keys) is { } result) return result;
        return null;
    }
}
