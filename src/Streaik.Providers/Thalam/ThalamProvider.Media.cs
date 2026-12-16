using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Thalam;

internal sealed partial class ThalamProvider
{
    private const int ImageLimit = 25 * 1024 * 1024;
    private const string ImagesPath = "images/generations";

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true), headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Mask is not null || request.MaskFile is not null || request.Markup is not null)
            throw new ProviderRequestException("Thalam supports reference images but not masks or markup.", 422);
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        payload.Remove("images");
        var references = new List<string>();
        foreach (var reference in request.Images ?? [])
        {
            if (reference.FileId is not null || reference.ImageUrl is null) throw new ProviderRequestException("Thalam requires an image URL or image data, not file IDs.", 422);
            references.Add(ImageReference(reference.ImageUrl, null));
        }
        var remaining = ImageLimit;
        foreach (var file in request.ImageFiles ?? [])
        {
            if (file.Length <= 0 || file.Length > remaining) throw new ProviderRequestException("Thalam source image exceeds the size limit.", 413);
            await using var stream = file.OpenReadStream();
            var encoded = await BoundedBase64Async(stream, remaining, ct);
            remaining -= (int)file.Length;
            references.Add(ImageReference(encoded, file.ContentType));
        }
        if (references.Count == 0) throw new ProviderRequestException("Thalam image editing requires a reference image.");
        if (references.Count == 1) NativeMediaOptions.Set(payload, "image", references[0]);
        else NativeMediaOptions.Set(payload, "image", references);
        return await ImagesAsync(payload, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ValidateImageStream(request.N, request.PartialImages);
        yield return NativeMediaOptions.CompletedImage(await GenerateImageAsync(request, headers, ct), edit: false);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ValidateImageStream(request.N, request.PartialImages);
        yield return NativeMediaOptions.CompletedImage(await EditImageAsync(request, headers, ct), edit: true);
    }

    private static void ValidateImageStream(int? count, int? partials)
    {
        if (count is > 1 || partials is > 0) throw new ProviderRequestException("Thalam streams only a single completed image.", 422);
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(Dictionary<string, JsonElement> payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Field(payload, "prompt"))) throw new ProviderRequestException("Thalam requires an image prompt.");
        // The native API returns a batch result. The gateway owns completion events and inline delivery.
        payload.Remove("stream");
        payload.Remove("partial_images");
        payload.Remove("response_format");
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, ImagesPath, payload, NativeHttp.Bearer(key), headers, Json, ct);
        var format = String(raw, "output_format") ?? Field(payload, "output_format");
        var assets = new List<string>();
        var images = new List<OpenAIImageData>();
        var remaining = ImageLimit;
        using var delivery = CreateClient(Assets);
        foreach (var item in Array(Property(raw, "data")))
        {
            var url = String(item, "url") ?? String(item, "image_url") ?? String(item, "imageUrl");
            var b64 = String(item, "b64_json") ?? String(item, "base64") ?? String(item, "data");
            if (!string.IsNullOrWhiteSpace(url)) assets.Add(url);
            if (!string.IsNullOrWhiteSpace(b64))
            {
                assets.Add(b64);
                if (b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var comma = b64.IndexOf(',');
                    if (comma <= 12 || !b64[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw new JsonException("Invalid Thalam image data URL.");
                    format ??= FormatFromMime(b64[5..(comma - 7)]);
                    b64 = b64[(comma + 1)..];
                }
                format ??= FormatFromMime(ImageMime(url));
            }
            else if (!string.IsNullOrWhiteSpace(url))
            {
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, ImageMime(url), remaining, ct);
                if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Expected a Thalam image asset.");
                b64 = data;
                format ??= FormatFromMime(mime);
            }
            else continue;

            if (!Base64.IsValid(b64, out var size) || size <= 0 || size > remaining)
                throw new JsonException("Invalid or oversized Thalam image.");
            remaining -= size;
            images.Add(new() { B64Json = b64, RevisedPrompt = String(item, "revised_prompt") });
        }
        if (images.Count == 0) throw new JsonException("Thalam returned no usable images.");
        var usage = Property(raw, "usage");
        return new()
        {
            Created = ProviderModelJson.ReadCreated(raw) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = images,
            Usage = usage.ValueKind == JsonValueKind.Object ? usage.Deserialize<OpenAIImageUsage>(Json) : null,
            Background = String(raw, "background"), Quality = String(raw, "quality"), Size = String(raw, "size") ?? Field(payload, "size"),
            OutputFormat = format, AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(
                NativeMediaOptions.Metadata(Id, new { response = NativeMediaOptions.SafeMediaResult(raw, key, assets),
                    headers = NativeHttp.SafeResponseMetadataHeaders(upstream) }), Json) }
        };
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Thalam requires speech text.");
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: new HashSet<string>(StringComparer.Ordinal) { "voice", "response_format", "speed", "instructions" });
        var format = SpeechWire.Format(Field(body, "response_format") ?? "mp3");
        NativeMediaOptions.Set(body, "response_format", format);
        // Thalam's native endpoint returns audio bytes even when the client wants SSE framing.
        body.Remove("stream_format");
        body.Remove("stream");
        using var client = CreateClient();
        using var message = NativeHttp.Post("audio/speech", body, NativeHttp.Bearer(ApiKey()), headers, Json, "audio/*");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var audio = response.Content;
        var mime = audio.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream")
        {
            mime = format switch { "mp3" => "audio/mpeg", "pcm" => "audio/pcm", _ => "audio/" + format };
            audio.Headers.ContentType = new MediaTypeHeaderValue(mime);
        }
        if (!mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || audio.Headers.ContentLength == 0)
            throw new IOException("Expected Thalam speech audio.");
        var result = new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new
        { contentType = mime, contentLength = audio.Headers.ContentLength, headers = NativeHttp.SafeResponseMetadataHeaders(response) }));
        response.Content = null;
        return result;
    }

    private static string ImageReference(string value, string? mime)
    {
        // External input URLs are passed to Thalam, not fetched by the gateway.
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0) return value;
        var data = value;
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma <= 12 || !value[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("Invalid Thalam image data URL.");
            mime = value[5..(comma - 7)];
            data = value[(comma + 1)..];
        }
        mime ??= "image/png";
        if (!MediaTypeHeaderValue.TryParse(mime, out var parsed) || parsed.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true
            || parsed.Parameters.Count != 0 || !Base64.IsValid(data, out var length) || length is <= 0 or > ImageLimit)
            throw new ProviderRequestException("Thalam requires a valid inline image or HTTP(S) URL.");
        return $"data:{mime};base64,{data}";
    }

    private static string? Field(Dictionary<string, JsonElement> fields, string name) => fields.GetValueOrDefault(name) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        _ => throw new ProviderRequestException($"Thalam {name} must be a string.")
    };
    private static string ImageMime(string? url) => Path.GetExtension(url?.Split('?', '#')[0])?.ToLowerInvariant() switch
    { ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/png" };
    private static string? FormatFromMime(string? mime) => mime?.ToLowerInvariant() switch
    { "image/jpeg" => "jpeg", "image/webp" => "webp", "image/gif" => "gif", "image/png" => "png", _ => null };
}
