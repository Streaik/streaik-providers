using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AIsaProvider
{
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "size", "n", "stream", "partial_images", "image", "image[]", "images", "mask", "mask[]", "files" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImagePayload(request.Model, request.Prompt, request.N, request.Size, request.AdditionalProperties);
        return await SendImageAsync("images/generations", JsonContent.Create(payload, options: Json), request.OutputFormat, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ImageFiles is not { Length: > 0 } && request.Images is not { Length: > 0 })
            throw new ProviderRequestException("AIsa image editing requires at least one image.");
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(ImagePayload(request.Model, request.Prompt, request.N, request.Size, request.AdditionalProperties)));
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image", file);
        foreach (var reference in request.Images ?? []) AddDataImage(form, "image", reference.ImageUrl);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        else if (request.Mask is { } reference) AddDataImage(form, "mask", reference.ImageUrl);
        return await SendImageAsync("images/edits", form, request.OutputFormat, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in CompletedImagesAsync(await GenerateImageAsync(request, headers, ct), false, ct)) yield return item;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in CompletedImagesAsync(await EditImageAsync(request, headers, ct), true, ct)) yield return item;
    }

    // Vercel carries inline images, while the native JSON result can carry legacy upstream URLs.
    internal static async Task InlineImagesAsync(HttpClient delivery, OpenAIImagesResponse result, CancellationToken ct)
    {
#pragma warning disable CS0618 // AIsa still returns legacy URLs for some image models.
        foreach (var image in result.Data ?? [])
            if (image is { B64Json: null or "", Url: { Length: > 0 } url })
            {
                var format = result.OutputFormat is "jpg" ? "jpeg" : result.OutputFormat ?? "png";
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, $"image/{format}", 20 * 1024 * 1024, ct);
                image.B64Json = $"data:{mime};base64,{data}";
            }
#pragma warning restore CS0618
    }

    private async IAsyncEnumerable<JsonElement> CompletedImagesAsync(OpenAIImagesResponse result, bool edit, [EnumeratorCancellation] CancellationToken ct)
    {
        using var delivery = CreateClient(AssetClient);
        foreach (var image in result.Data ?? throw new JsonException("AIsa returned no images."))
        {
            yield return await CompatibleImageGeneration.CompleteAsStreamAsync(delivery, new OpenAIImagesResponse
            {
                Data = [image], Created = result.Created, Usage = result.Usage, Size = result.Size,
                OutputFormat = result.OutputFormat, Quality = result.Quality, Background = result.Background,
                AdditionalProperties = result.AdditionalProperties
            }, edit, ct);
        }
    }

    private async Task<OpenAIImagesResponse> SendImageAsync(string path, HttpContent content, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        using (var client = CreateClient())
        using (var response = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", ApiKey(), headers, ct))
            return CompatibleImageGeneration.ReadResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), Id, format ?? "png");
    }

    private static Dictionary<string, JsonElement> ImagePayload(string model, string prompt, int? n, string? size,
        IReadOnlyDictionary<string, JsonElement>? options)
    {
        var payload = NativeMediaOptions.Read(Id, options, ImageFields);
        payload["model"] = JsonSerializer.SerializeToElement(model);
        payload["prompt"] = JsonSerializer.SerializeToElement(prompt);
        if (n is not null) payload["n"] = JsonSerializer.SerializeToElement(n);
        if (size is not null) payload["size"] = JsonSerializer.SerializeToElement(size);
        return payload;
    }
}
