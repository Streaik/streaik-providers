using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class NanoGPTProvider : IImageProvider, IStreamingImagesProvider
{
    private const string ImageGenerations = "v1/images/generations";
    private static readonly HashSet<string> ImageOptions = new(StringComparer.OrdinalIgnoreCase)
    { "n", "size", "quality", "output_format", "background" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: ImageOptions);
        ImageFields(body, request.ResponseFormat ?? "b64_json");
        return SendImagesAsync(ImageGenerations, JsonContent.Create(body, options: Json), request.OutputFormat, request.Quality,
            request.Size, headers, ct, keepUrls: request.ResponseFormat == "url");
    }

    internal async Task<OpenAIImagesResponse> GenerateWithReferencesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = EditFields(request);
        var images = new List<string>();
        foreach (var file in request.ImageFiles ?? []) images.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
        foreach (var reference in request.Images ?? [])
            images.Add(reference.ImageUrl ?? throw new ProviderRequestException("NanoGPT requires image data or a URL."));
        if (images.Count == 1) NativeMediaOptions.Set(body, "imageDataUrl", images[0]);
        else if (images.Count > 1) NativeMediaOptions.Set(body, "imageDataUrls", images);
        if (request.MaskFile is { } mask) NativeMediaOptions.Set(body, "maskDataUrl", await CompatibleImageGeneration.DataImageAsync(mask, ct));
        else if (request.Mask?.ImageUrl is { } maskReference) NativeMediaOptions.Set(body, "maskDataUrl", maskReference);
        return await SendImagesAsync(ImageGenerations, JsonContent.Create(body, options: Json), request.OutputFormat, request.Quality,
            request.Size, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(EditFields(request)));
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image[]", file);
        foreach (var image in request.Images ?? []) AddNanoImage(form, "image[]", image.ImageUrl);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        else if (request.Mask is { } reference) AddNanoImage(form, "mask", reference.ImageUrl);
        return await SendImagesAsync("v1/images/edits", form, request.OutputFormat, request.Quality, request.Size, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(InlineForStreamAsync(GenerateImageAsync(request, headers, ct), ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private async Task<OpenAIImagesResponse> InlineForStreamAsync(Task<OpenAIImagesResponse> pending, CancellationToken ct)
    {
        var result = await pending;
        using var delivery = CreateClient(Delivery);
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        return result;
    }

    private async Task<OpenAIImagesResponse> SendImagesAsync(string path, HttpContent content, string? format, string? quality,
        string? size, IReadOnlyDictionary<string, string> headers, CancellationToken ct, bool keepUrls = false)
    {
        using (content)
        using (var client = CreateClient())
        {
            var key = ApiKey();
            var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
            var normalized = ToObject(body);
            if (normalized["data"] is JsonArray images)
                foreach (var image in images.OfType<JsonObject>())
                {
                    if (image["b64_json"] is null && image["base64"] is { } alias) image["b64_json"] = alias.DeepClone();
                    image.Remove("base64");
                    var encoded = image["b64_json"] is JsonValue scalar && scalar.TryGetValue<string>(out var base64) ? base64 : null;
                    if (encoded is null && image["url"] is JsonValue url && url.TryGetValue<string>(out var location)
                        && location.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) encoded = location;
                    if (encoded is not null)
                    {
                        if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        {
                            var inline = DecodeDataUrl(encoded, "image", 20 * 1024 * 1024);
                            encoded = inline.Data;
                            format ??= inline.Mime[6..];
                        }
                        if (!Base64.IsValid(encoded, out var length) || length == 0) throw new JsonException("NanoGPT returned invalid base64 image data.");
                        image["b64_json"] = encoded;
                        if (image["content_type"] is JsonValue type && type.TryGetValue<string>(out var mime) && mime.StartsWith("image/", StringComparison.Ordinal))
                            format ??= mime[6..];
                    }
                }
            var result = CompatibleImageGeneration.ReadResult(JsonSerializer.SerializeToElement(normalized, Json), Id, format ?? "png", wrapProviderMetadata: true);
            result.Quality ??= quality;
            result.Size ??= size;
            result.AdditionalProperties!["providerMetadata"] = NativeMediaOptions.SafeResult(result.AdditionalProperties["providerMetadata"], key);
            if (!keepUrls)
            {
                using var delivery = CreateClient(Delivery);
                await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
            }
            return result;
        }
    }

    private static void AddNanoImage(MultipartFormDataContent form, string name, string? value)
    {
        if (value is not null && Base64.IsValid(value, out var length) && length > 0) value = $"data:image/png;base64,{value}";
        AddDataImage(form, name, value);
    }

    private static Dictionary<string, JsonElement> EditFields(OpenAIImageEditRequest request)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: ImageOptions);
        ImageFields(body, "b64_json");
        foreach (var name in body.Keys.Where(x => x.ToLowerInvariant() is "image" or "image[]" or "images" or "mask").ToArray()) body.Remove(name);
        return body;
    }

    private static void ImageFields(Dictionary<string, JsonElement> body, string format)
    {
        foreach (var name in body.Keys.Where(x => x.ToLowerInvariant() is "stream" or "partial_images" or "response_format").ToArray()) body.Remove(name);
        NativeMediaOptions.Set(body, "response_format", format);
    }

    private static (string Data, string Mime) DecodeDataUrl(string value, string family, int limit)
    {
        var comma = value.IndexOf(',');
        if (comma is < 12 or > 96 || !value[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            throw new JsonException("NanoGPT returned an invalid media data URL.");
        var mime = value[5..(comma - 7)];
        var data = value.AsSpan(comma + 1);
        if (!mime.StartsWith(family + "/", StringComparison.OrdinalIgnoreCase) || mime.Length <= family.Length + 1
            || !mime.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '+' or '-')
            || !Base64.IsValid(data, out var length) || length == 0 || length > limit)
            throw new JsonException("NanoGPT returned invalid inline media.");
        return (data.ToString(), mime.ToLowerInvariant());
    }
}
