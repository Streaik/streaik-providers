using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class ModelsLabProvider : IImageModelRoutingProvider, ISpeechProvider, IChatAudioRoutingProvider, IVideoProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private const int AudioLimit = 32 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "key", "model", "model_id", "prompt", "stream" };
    private static readonly string[] OutputFields = ["output", "proxy_links", "links", "future_links"];

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => model == "flux" || OptionalApiKey() is { Length: > 0 } key
            && (await PublicImagesAsync(key, ct)).Any(item => item.Id == model);

    public bool IsSpeechModel(string model) => model is "music_gen" or "sfx";
    public bool IsTranscriptionModel(string model) => false;
    internal static bool IsVideoModel(string model) => model is "cogvideox" or "wanx" or "wan2.1" or "wan2.2" or "ltx-2.3";

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Stream == true || request.PartialImages is > 0)
            throw new ProviderRequestException("ModelsLab does not stream image generation.", 422);
        var key = ApiKey();
        var body = Payload(request.Prompt, request.Model, key, request.AdditionalProperties);
        if (request.Size is { Length: > 0 } size && size != "auto")
        {
            var dimensions = size.Split('x');
            if (dimensions.Length != 2 || !int.TryParse(dimensions[0], out var width) || !int.TryParse(dimensions[1], out var height) || width <= 0 || height <= 0)
                throw new ProviderRequestException("ModelsLab image size must use WIDTHxHEIGHT.");
            NativeVideoMedia.Default(body, "width", width);
            NativeVideoMedia.Default(body, "height", height);
        }
        if (request.N is { } count) NativeVideoMedia.Default(body, "samples", count);
        var result = await CompleteMediaAsync("images", "text2img", body, key, headers, ct);
        var outputs = RequiredOutputs(result.Body);
        var images = new List<OpenAIImageData>();
        string? mime = null;
        foreach (var output in outputs)
        {
            var asset = await ResolveAssetAsync(output, "image/png", ImageLimit, ct);
            mime ??= asset.Mime;
            images.Add(new() { B64Json = asset.Data });
        }
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = images, OutputFormat = mime?[6..],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(ResultMetadata(result.Body, key), Json) } };
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("ModelsLab image editing is not supported on this route.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Use ModelsLab music_gen or sfx for audio generation.", 422);
        var key = ApiKey();
        var body = Payload(request.Input, null, key, request.AdditionalProperties);
        var result = await CompleteMediaAsync("voice", request.Model, body, key, headers, ct);
        var (data, mime) = await ResolveAssetAsync(RequiredOutputs(result.Body)[0], "audio/mpeg", AudioLimit, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(data));
        content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return new SpeechProviderResponse(content, ResultMetadata(result.Body, key))
        {
            ResponseBody = SafeMediaResult(result.Body, key, PrivateValues(result.Body)), ResponseHeaders = result.Headers
        };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Image is not null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true)
            throw new ProviderRequestException("ModelsLab text-to-video does not accept typed media references.", 422);
        var key = ApiKey();
        var body = Payload(request.Prompt, request.Model, key, request.ProviderOptions);
        var route = request.Model is "wan2.1" or "wan2.2" or "ltx-2.3" ? "text2video_ultra" : "text2video";
        var result = await MediaPostAsync("api/v6/video/" + route, body, key, headers, ct);
        EnsureValidStatus(result.Body, key);
        var id = JobId(result.Body);
        return new() { Operation = JsonSerializer.Serialize(new VideoJob(id, request.Model), Json),
            ProviderMetadata = ResultMetadata(result.Body, key), Response = VideoResponse(result, request.Model) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        VideoJob job;
        try { job = JsonSerializer.Deserialize<VideoJob>(operation, Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new ProviderRequestException("Invalid ModelsLab video operation."); }
        if (!NativeVideoMedia.ValidId(job.Id)) throw new ProviderRequestException("Invalid ModelsLab video operation ID.");
        var key = ApiKey();
        var result = await PollAsync("video", job.Id, key, headers, ct);
        var metadata = ResultMetadata(result.Body, key);
        var response = VideoResponse(result, job.Model);
        if (Failed(result.Body)) return new VideoOperationErrorResult { Error = Failure(result.Body, key), ProviderMetadata = metadata, Response = response };
        EnsureValidStatus(result.Body, key);
        if (Pending(result.Body)) return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        var files = new List<VideoOperationVideoData>();
        foreach (var output in RequiredOutputs(result.Body))
        {
            var (data, mime) = await ResolveAssetAsync(output, "video/mp4", NativeVideoMedia.InlineLimit, ct);
            files.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = files, ProviderMetadata = metadata, Response = response };
    }

    private async Task<MediaResult> CompleteMediaAsync(string family, string route, Dictionary<string, JsonElement> body, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await MediaPostAsync($"api/v6/{family}/{route}", body, key, headers, ct);
        EnsureValidStatus(result.Body, key);
        if (!Pending(result.Body)) return result;
        var id = JobId(result.Body);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            do
            {
                var delay = result.RetryAfter ?? TimeSpan.FromSeconds(2);
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 0.1, 600)), budget.Token);
                result = await PollAsync(family, id, key, headers, budget.Token);
                EnsureValidStatus(result.Body, key);
            } while (Pending(result.Body));
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new ProviderRequestException("ModelsLab generation did not complete within ten minutes.", 504);
        }
    }

    private Task<MediaResult> PollAsync(string family, string id, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        // Never send the key to a URL obtained from a response. All three APIs expose fixed fetch routes.
        => MediaPostAsync($"api/v6/{family}/fetch/{Uri.EscapeDataString(id)}", new() { ["key"] = JsonSerializer.SerializeToElement(key) }, key, headers, ct);

    private async Task<MediaResult> MediaPostAsync(string path, Dictionary<string, JsonElement> body, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: Json) };
        Bearer(key)(request.Headers);
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return new(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), NativeHttp.SafeResponseMetadataHeaders(response), response.Headers.RetryAfter?.Delta);
    }

    private static Dictionary<string, JsonElement> Payload(string? prompt, string? model, string key, IReadOnlyDictionary<string, JsonElement>? options)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("ModelsLab requires a prompt.");
        var body = Read(Id, options, Controls, legacyMetadata: true);
        Set(body, "key", key);
        if (model is not null) Set(body, "model_id", model);
        Set(body, "prompt", prompt);
        return body;
    }

    private async Task<(string Data, string Mime)> ResolveAssetAsync(string output, string fallback, int limit, CancellationToken ct)
    {
        var family = fallback[..(fallback.IndexOf('/') + 1)];
        if (output.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            using var assets = CreateClient(Assets);
            var extension = Path.GetExtension(PublicMediaDelivery.RequirePublicHttpsUri(output).AbsolutePath).ToLowerInvariant();
            var mime = (family, extension) switch
            {
                ("image/", ".jpg" or ".jpeg") => "image/jpeg", ("image/", ".webp") => "image/webp",
                ("audio/", ".wav") => "audio/wav", ("audio/", ".ogg") => "audio/ogg", ("audio/", ".flac") => "audio/flac",
                ("video/", ".webm") => "video/webm", ("video/", ".mov") => "video/quicktime", _ => fallback
            };
            return await PublicMediaDelivery.DownloadAsync(assets, output, mime, limit, ct);
        }
        var data = output;
        var mediaType = fallback;
        if (output.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = output.IndexOf(',');
            if (comma < 0 || !output[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Invalid ModelsLab data URL.");
            mediaType = output[5..(comma - 7)];
            if (!mediaType.StartsWith(family, StringComparison.OrdinalIgnoreCase) || !MediaTypeHeaderValue.TryParse(mediaType, out _))
                throw new IOException("Unexpected ModelsLab media type.");
            data = output[(comma + 1)..];
        }
        if (data.Length > (limit + 2L) / 3 * 4) throw new ProviderRequestException("Media exceeds the gateway's inline size limit.", 413);
        if (!System.Buffers.Text.Base64.IsValid(data, out var length) || length == 0) throw new IOException("Invalid ModelsLab base64 output.");
        if (length > limit) throw new ProviderRequestException("Media exceeds the gateway's inline size limit.", 413);
        return (data, mediaType);
    }

    private static IEnumerable<string> OutputValues(JsonElement body, string field)
        => Array(Property(body, field)).Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()!).Where(value => !string.IsNullOrWhiteSpace(value));

    private static string[] RequiredOutputs(JsonElement body)
        => OutputFields.Select(name => OutputValues(body, name).ToArray()).FirstOrDefault(values => values.Length > 0)
            ?? throw new IOException("ModelsLab completed without an output.");

    private static IEnumerable<string> PrivateValues(JsonElement body) => OutputFields.SelectMany(field => OutputValues(body, field))
        .Concat(new[] { String(body, "fetch_result") }.OfType<string>());
    private static Dictionary<string, JsonElement> ResultMetadata(JsonElement body, string key) => Metadata(Id, SafeMediaResult(body, key, PrivateValues(body)));
    private static HeaderResponseData VideoResponse(MediaResult result, string model) => new() { Timestamp = DateTime.UtcNow, ModelId = model, Headers = result.Headers };

    private static string JobId(JsonElement body)
    {
        var id = Property(body, "id");
        var value = id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number)
            ? number.ToString(CultureInfo.InvariantCulture) : String(body, "id");
        return NativeVideoMedia.ValidId(value) ? value! : throw new IOException("ModelsLab did not return a valid generation ID.");
    }

    private static string? Status(JsonElement body) => String(body, "status")?.ToLowerInvariant();
    private static bool Pending(JsonElement body) => Status(body) is "processing" or "queued" or "pending";
    private static bool Failed(JsonElement body) => Status(body) is "error" or "failed" or "canceled" or "cancelled";
    private static string Failure(JsonElement body, string key) => ProviderErrorText.Sanitize(String(body, "message") ?? String(body, "error"), [key])
        ?? "ModelsLab generation failed.";

    private static void EnsureValidStatus(JsonElement body, string key)
    {
        if (Failed(body)) throw new ProviderRequestException(Failure(body, key), 502);
        if (!Pending(body) && Status(body) != "success") throw new IOException("Unexpected ModelsLab generation status.");
    }

    private sealed record MediaResult(JsonElement Body, Dictionary<string, string> Headers, TimeSpan? RetryAfter);
    private sealed record VideoJob(string Id, string Model);
}
