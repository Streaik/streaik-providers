using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AIgatewayProvider : IStreamingImagesProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "n", "size", "quality", "style", "response_format", "stream", "partial_images",
        "image", "images", "image[]", "image_url", "mask", "mask_url"
    };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImagePayload(request.Model, request.Prompt, request.N, request.Size, request.AdditionalProperties);
        if (request.Quality is { } quality) fields["quality"] = quality;
        if (request.Style is { } style) fields["style"] = style;
        return SendImageAsync("images/generations", JsonContent.Create(fields, options: Json), request.OutputFormat, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        if ((request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) == 0)
            throw new ProviderRequestException("AIgateway image edits require at least one image.");
        AddFields(form, ImagePayload(request.Model, request.Prompt, request.N, request.Size, request.AdditionalProperties));
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image", file);
        foreach (var image in request.Images ?? [])
        {
            if (image.ImageUrl is { } url && url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) AddDataImage(form, "image", url);
            else form.Add(new StringContent(RequireImageReference(image.ImageUrl)), "image_url");
        }
        if (request.MaskFile is not null && request.Mask is not null) throw new ProviderRequestException("Provide only one mask.");
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        if (request.Mask is { } reference) AddDataImage(form, "mask", reference.ImageUrl);
        return await SendImageAsync("images/edits", form, request.OutputFormat, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), edit: true, ct);

    private static JsonObject ImagePayload(string model, string prompt, int? count, string? size, Dictionary<string, JsonElement>? options)
    {
        var fields = ToObject(NativeMediaOptions.Read(Id, options, ImageFields));
        fields["model"] = model;
        fields["prompt"] = prompt;
        fields["response_format"] = "b64_json";
        if (count is { } n) fields["n"] = n;
        if (size is not null) fields["size"] = size;
        return fields;
    }

    private async Task<OpenAIImagesResponse> SendImageAsync(string path, HttpContent content, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        using (var client = CreateClient())
        {
            var key = ApiKey();
            var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
            if (Property(body, "data") is not { ValueKind: JsonValueKind.Array } images || images.GetArrayLength() == 0)
                throw new JsonException("AIgateway returned no images.");
            var assetUrls = images.EnumerateArray().Select(image => String(image, "url")).OfType<string>().ToArray();
            var clean = CleanMedia(body, key, assetUrls);
            var result = (JsonObject)clean.DeepClone();
            var outputs = result["data"]!.AsArray();
            using var assets = CreateClient(Assets);
            var fallback = (String(body, "output_format") ?? format)?.ToLowerInvariant() switch
            {
                "jpg" or "jpeg" => "jpeg", "webp" => "webp", "gif" => "gif", _ => "png"
            };
            string? outputFormat = null;
            for (var index = 0; index < images.GetArrayLength(); index++)
            {
                if (outputs[index] is not JsonObject output) throw new JsonException("Invalid AIgateway image object.");
                var image = images[index];
                var imageFormat = fallback;
                if (String(image, "b64_json") is { Length: > 0 } data)
                {
                    if (data.Length > (ImageLimit + 2) / 3 * 4) throw new ProviderRequestException("AIgateway image exceeds the inline size limit.", 413);
                    output["b64_json"] = data;
                }
                else if (String(image, "url") is { Length: > 0 } url)
                {
                    var (base64, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, $"image/{fallback}", ImageLimit, ct);
                    imageFormat = mime switch
                    {
                        "image/jpeg" => "jpeg", "image/png" => "png", "image/webp" => "webp", "image/gif" => "gif",
                        _ => throw new IOException("AIgateway returned an unsupported image type.")
                    };
                    output["b64_json"] = base64;
                }
                else throw new JsonException("AIgateway returned neither inline image data nor a media URL.");
                if (outputFormat is not null && outputFormat != imageFormat) throw new JsonException("AIgateway returned mixed image formats.");
                outputFormat = imageFormat;
            }
            result["output_format"] = outputFormat;
            return CompatibleImageGeneration.ReadInlineResult(JsonSerializer.SerializeToElement(result, Json), Id, fallback, clean);
        }
    }

    private static string RequireImageReference(string? url)
    {
        try { return PublicMediaDelivery.RequirePublicHttpsUri(url).AbsoluteUri; }
        catch (IOException) { throw new ProviderRequestException("AIgateway image references must be inline images or HTTPS URLs."); }
    }
}
