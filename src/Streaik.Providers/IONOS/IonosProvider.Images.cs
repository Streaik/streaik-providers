using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class IonosProvider
{
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "n", "size", "stream", "partial_images", "image", "images", "mask", "url", "mask_image",
        "files", "seed", "aspect_ratio", "aspectRatio"
    };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImagePayload(request.AdditionalProperties, request.Model, request.Prompt, request.N,
            request.Size, request.OutputFormat, request.User);
        return await SendImageAsync("images/generations", JsonContent.Create(payload, options: Json), payload, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if ((request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0) != 1)
            throw new ProviderRequestException("IONOS image edits require exactly one input image.", 422);
        if (request.Mask is not null && request.MaskFile is not null)
            throw new ProviderRequestException("IONOS image edits accept only one mask.", 422);

        var payload = ImagePayload(request.AdditionalProperties, request.Model, request.Prompt, request.N,
            request.Size, request.OutputFormat, request.User);
        payload["url"] = request.Images is { Length: 1 } images ? ImageReference(images[0], mask: false)
            : await ImageDataUrlAsync(request.ImageFiles![0], ct);
        if (request.Mask is { } mask) payload["mask_image"] = ImageReference(mask, mask: true);
        else if (request.MaskFile is { } file) payload["mask_image"] = await ImageDataUrlAsync(file, ct);

        using var form = new MultipartFormDataContent();
        AddFields(form, payload);
        return await SendImageAsync("images/edits", form, payload, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        result.Size ??= request.Size;
        await foreach (var part in CompleteImagesAsync(result, edit: false, ct)) yield return part;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        result.Size ??= request.Size;
        await foreach (var part in CompleteImagesAsync(result, edit: true, ct)) yield return part;
    }

    private async IAsyncEnumerable<JsonElement> CompleteImagesAsync(OpenAIImagesResponse result, bool edit,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var delivery = CreateClient(DeliveryClient);
        foreach (var image in result.Data!)
        {
            ct.ThrowIfCancellationRequested();
            var single = new OpenAIImagesResponse { Created = result.Created, Data = [image], Usage = result.Usage,
                OutputFormat = result.OutputFormat, Size = result.Size, Background = result.Background, Quality = result.Quality,
                AdditionalProperties = result.AdditionalProperties };
            yield return await CompatibleImageGeneration.CompleteAsStreamAsync(delivery, single, edit, ct);
        }
    }

    private async Task<OpenAIImagesResponse> SendImageAsync(string path, HttpContent content, JsonObject payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        using (var client = CreateClient())
        using (var response = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", ApiKey(), headers, ct))
        {
            var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            return CompatibleImageGeneration.ReadResult(body, Id, ReadFormat(payload));
        }
    }

    private static string ReadFormat(JsonObject payload)
        => payload["output_format"] is JsonValue value && value.TryGetValue<string>(out var format) ? format : "png";

    private static JsonObject ImagePayload(Dictionary<string, JsonElement>? options, string model, string prompt, int? n,
        string? size, string? format, string? user)
    {
        var native = NativeMediaOptions.Read(Id, options, ImageFields);
        var alias = native.GetValueOrDefault("outputFormat");
        foreach (var key in native.Keys.Where(key => key.Equals("outputFormat", StringComparison.OrdinalIgnoreCase)
            || key != "output_format" && key.Equals("output_format", StringComparison.OrdinalIgnoreCase)
            || key != "user" && key.Equals("user", StringComparison.OrdinalIgnoreCase)).ToArray()) native.Remove(key);
        var payload = ToObject(native);
        if (format is null && payload["output_format"] is null && alias.ValueKind == JsonValueKind.String) format = alias.GetString();
        payload["model"] = model;
        payload["prompt"] = prompt;
        payload["size"] = string.IsNullOrWhiteSpace(size) ? "1024*1024" : size.Trim().Replace('x', '*').Replace('X', '*');
        if (n is { } count) payload["n"] = count;
        if (format is not null) payload["output_format"] = format;
        if (user is not null) payload["user"] = user;
        return payload;
    }

    private static string ImageReference(OpenAIImageReference image, bool mask)
    {
        if (!string.IsNullOrWhiteSpace(image.FileId))
            throw new ProviderRequestException("IONOS image edits do not support file_id references.", 422);
        if (image.ImageUrl is not { Length: > 0 } url)
            throw new ProviderRequestException("IONOS image references require image_url.");
        if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && url.Contains(";base64,", StringComparison.OrdinalIgnoreCase))
            return url;
        if (!mask && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http") return url;
        throw new ProviderRequestException(mask ? "IONOS masks require inline base64 image data." : "Invalid IONOS image reference.");
    }

    private static async Task<string> ImageDataUrlAsync(IFormFile file, CancellationToken ct)
    {
        if (file.Length == 0) throw new ProviderRequestException("Empty IONOS image upload.");
        var type = string.IsNullOrWhiteSpace(file.ContentType) ? "image/png" : file.ContentType;
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(type, out var mediaType)
            || mediaType.MediaType is not { } mime || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("IONOS requires an image upload.", 415);
        await using var stream = file.OpenReadStream();
        return $"data:{mime};base64,{await BoundedBase64Async(stream, 20 * 1024 * 1024, ct)}";
    }
}
