using System.Buffers.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class FastRouterProvider : IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider,
    ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    private const int ImageLimit = 25 * 1024 * 1024, AudioLimit = 25 * 1024 * 1024;
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, legacyMetadata: true,
        acceptPlainText: true, bracketBatchArrays: true);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        fields.Remove("stream_format");
        fields.Remove("stream");
        if (request.Model.StartsWith("sarvam/", StringComparison.Ordinal))
        {
            if (fields.Remove("response_format", out var codec)) fields.TryAdd("output_audio_codec", codec);
            if (fields.Remove("voice", out var voice)) fields.TryAdd("speaker", voice);
            if (fields.Remove("speed", out var speed)) fields.TryAdd("pace", speed);
        }
        else if (request.Model.StartsWith("elevenlabs/", StringComparison.Ordinal) && fields.ContainsKey("output_format"))
        {
            // Prefer a model-native codec over the compatibility alias when both were supplied.
            fields.Remove("response_format");
        }
        else if (!request.Model.StartsWith("openai/", StringComparison.Ordinal) && fields.Remove("response_format", out var codec))
            fields.TryAdd("output_audio_codec", codec);
        var format = SpeechWire.Format(new[] { "output_audio_codec", "output_format", "response_format" }
            .Select(name => fields.GetValueOrDefault(name)).FirstOrDefault(value => value.ValueKind == JsonValueKind.String)
            is { ValueKind: JsonValueKind.String } rawCodec ? rawCodec.GetString()?.Split('_')[0] : "wav");
        var key = ApiKey();
        using var content = JsonContent.Create(fields, options: Json);
        var raw = await SendMediaAsync(HttpMethod.Post, "audio/speech", content, key, headers, ct);
        var clips = Array(Property(raw.Body, "audios")).Where(clip => clip.ValueKind == JsonValueKind.String).Select(clip => clip.GetString()!).ToArray();
        if (clips.FirstOrDefault() is not { Length: > 0 } clip) throw new JsonException("FastRouter returned no speech audio.");
        _ = InlineLength(clip, AudioLimit);
        var metadata = SafeMediaResult(raw.Body, key, clips);
        var bytes = Convert.FromBase64String(clip);
        var mime = bytes.AsSpan().StartsWith("RIFF"u8) && bytes.Length >= 12 && bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8)
            ? "audio/wav" : format switch
        {
            "mp3" => "audio/mpeg", "wav" or "wave" => "audio/wav", "aac" => "audio/aac", "opus" => "audio/opus",
            "flac" => "audio/flac", "ogg" => "audio/ogg", "pcm" => "audio/pcm", _ => "application/octet-stream"
        };
        return new SpeechProviderResponse(new ByteArrayContent(bytes) { Headers = { ContentType = new(mime) } },
            Metadata(Id, metadata)) { ResponseBody = metadata, ResponseHeaders = raw.Headers };
    }

    // FastRouter returns a complete clip. Streaik frames it when a client asks for SSE.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, request.Stream != true && request.ResponseFormat == "url", headers, ct);

    private async Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, bool urls,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImageFields(request, urls);
        using var content = JsonContent.Create(fields, options: Json);
        return await ImagesAsync("images/generations", content, request.OutputFormat, urls, headers, ct);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditAsync(request, request.Stream != true && request.AdditionalProperties?.GetValueOrDefault("response_format")
            is { ValueKind: JsonValueKind.String } format && format.GetString() == "url", headers, ct);

    private async Task<OpenAIImagesResponse> EditAsync(OpenAIImageEditRequest request, bool urls,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var fields = ImageFields(request, urls);
        foreach (var name in new[] { "image", "images", "image_url", "mask", "mask_url" }) fields.Remove(name);
        foreach (var (name, value) in fields) AddField(form, name, value);
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image", file);
        foreach (var reference in request.Images ?? [])
            form.Add(new StringContent(reference.ImageUrl ?? throw new ProviderRequestException("FastRouter image edits require a URL, inline data, or upload.")), "image_url");
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        if (request.Mask is { } maskReference)
            form.Add(new StringContent(maskReference.ImageUrl ?? throw new ProviderRequestException("FastRouter image masks require a URL, inline data, or upload.")), "mask_url");
        return await ImagesAsync("images/edits", form, request.OutputFormat, urls, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateAsync(request, false, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditAsync(request, false, headers, ct), true, ct);

    private static Dictionary<string, JsonElement> ImageFields<T>(T request, bool urls)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        fields.Remove("stream");
        fields.Remove("partial_images");
        Set(fields, "response_format", urls ? "url" : "b64_json");
        return fields;
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string endpoint, HttpContent content, string? format, bool urls,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        var key = ApiKey();
        try
        {
            var start = await SendMediaAsync(HttpMethod.Post, endpoint, content, key, headers, token);
            var result = start;
            var task = Scalar(start.Body, "taskId") ?? Scalar(start.Body, "task_id");
            while (true)
            {
                var status = String(Property(result.Body, "fastrouter_assets"), "status") ?? String(result.Body, "status");
                if (Failed(status)) throw new ProviderRequestException("FastRouter image generation failed.", 502);
                if (ImageAssets(result.Body).Any() || task is null) break;
                if (!NativeVideoMedia.ValidId(task)) throw new JsonException("FastRouter returned an invalid image task ID.");
                if (Completed(status)) break;
                if (result != start) await Task.Delay(TimeSpan.FromSeconds(2), token);
                result = await SendMediaAsync(HttpMethod.Get, "images/" + Uri.EscapeDataString(task), null, key, headers, token);
            }

            var assets = ImageAssets(result.Body).ToArray();
            if (assets.Length == 0) throw new JsonException("FastRouter returned no images.");
            var safe = SafeMediaResult(result.Body, key, MediaValues(result.Body, Array(Property(result.Body, "data")), "b64_json"));
            var started = result == start ? safe : SafeMediaResult(start.Body, key, MediaValues(start.Body, Array(Property(start.Body, "data")), "b64_json"));
            var response = new OpenAIImagesResponse
            {
                Created = ProviderModelJson.ReadCreated(safe) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Background = String(safe, "background"), Quality = String(safe, "quality"), Size = String(safe, "size"),
                OutputFormat = String(safe, "output_format") ?? format,
                Usage = Property(safe, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage.Deserialize<OpenAIImageUsage>(Json) : null,
                Data = [], AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(
                    Metadata(Id, new { create = started, result = safe, headers = result.Headers }), Json) }
            };
            using var delivery = CreateClient(Assets);
            var remaining = ImageLimit;
            foreach (var asset in assets)
            {
                var image = new OpenAIImageData { RevisedPrompt = ProviderErrorText.Sanitize(asset.Revised, [key]) };
                if (urls && asset.Url && !asset.Value.Contains(key, StringComparison.Ordinal))
                {
#pragma warning disable CS0618 // The client explicitly requested the legacy URL format.
                    image.Url = PublicMediaDelivery.RequirePublicHttpsUri(asset.Value).AbsoluteUri;
#pragma warning restore CS0618
                }
                else
                {
                    var (data, mime) = await InlineAsync(delivery, asset, ImageMime(response.OutputFormat), key, remaining, token);
                    remaining -= InlineLength(data, remaining);
                    image.B64Json = data;
                    response.OutputFormat ??= mime[6..];
                }
                response.Data.Add(image);
            }
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("FastRouter image operation timed out.", 504);
        }
    }

    private static IEnumerable<Asset> ImageAssets(JsonElement body)
    {
        var found = false;
        foreach (var item in Array(Property(body, "data")))
        {
            if (String(item, "b64_json") is { Length: > 0 } data)
            { found = true; yield return new(data, false, String(item, "revised_prompt")); }
            else if (String(item, "url") is { Length: > 0 } url)
            { found = true; yield return new(url, true, String(item, "revised_prompt")); }
        }
        if (!found)
            foreach (var asset in AssetUrls(body)) yield return asset;
    }

    private static IEnumerable<Asset> AssetUrls(JsonElement body)
        => Array(Property(Property(body, "fastrouter_assets"), "urls")).Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => new Asset(value.GetString()!, true));

    private static IEnumerable<string> MediaValues(JsonElement body, IEnumerable<JsonElement> items, string inlineField)
        => items.SelectMany(item => new[] { String(item, "url"), String(item, inlineField) }).OfType<string>()
            .Concat(AssetUrls(body).Select(asset => asset.Value)).Where(value => value.Length > 0).Distinct(StringComparer.Ordinal);

    private static string ImageMime(string? format) => format?.ToLowerInvariant() switch
    { "jpg" or "jpeg" => "image/jpeg", "webp" => "image/webp", "gif" => "image/gif", _ => "image/png" };

    private static void AddField(MultipartFormDataContent form, string name, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) AddField(form, name, item);
        else if (value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
    }

    private async Task<MediaResult> SendMediaAsync(HttpMethod method, string endpoint, HttpContent? content, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(method, endpoint) { Content = content };
        request.Headers.Authorization = new("Bearer", key);
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct,
            errorText: body => String(body, "error") ?? String(Property(body, "error"), "message"),
            errorCode: body => Scalar(Property(body, "error"), "code"));
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (body.ValueKind != JsonValueKind.Object) throw new JsonException("FastRouter returned no JSON object.");
        return new(body, NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private static async Task<(string Data, string Mime)> InlineAsync(HttpClient delivery, Asset asset, string fallback, string key, int limit, CancellationToken ct)
    {
        if (!asset.Url) return (asset.Value, fallback);
        if (asset.Value.Contains(key, StringComparison.Ordinal)) throw new JsonException("Invalid FastRouter asset URL.");
        return await PublicMediaDelivery.DownloadAsync(delivery, asset.Value, fallback, limit, ct);
    }

    private static int InlineLength(string data, int limit)
        => Base64.IsValid(data, out var length) && length > 0 && length <= limit
            ? length : throw new JsonException("FastRouter returned invalid or oversized inline media.");

    private static string? Scalar(JsonElement body, string name) => Property(body, name) switch
    { { ValueKind: JsonValueKind.String } value => value.GetString(), { ValueKind: JsonValueKind.Number } value => value.GetRawText(), _ => null };

    private static bool Failed(string? status) => status?.Trim().ToLowerInvariant() is "failed" or "error" or "cancelled" or "canceled";
    private static bool Completed(string? status) => status?.Trim().ToLowerInvariant() is "succeed" or "succeeded" or "completed";
    private sealed record Asset(string Value, bool Url, string? Revised = null);
    private sealed record MediaResult(JsonElement Body, Dictionary<string, string> Headers);
}
