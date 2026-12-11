using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AIHubMix;

internal sealed partial class AIHubMixProvider : IImageModelRoutingProvider, IStreamingImagesProvider
{
    private const string ImagePath = "images/generations";
    private const int ImageLimit = 20 * 1024 * 1024;

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, ImagePath, ImagePayload(request, stream: false), Bearer(ApiKey()), headers, Json, ct);
        return await ReadImagesAsync(body, request.OutputFormat, ct);
    }

    private async Task<OpenAIImagesResponse> ReadImagesAsync(JsonElement body, string? format, CancellationToken ct)
    {
        var result = CompatibleImageGeneration.ReadResult(body, Id, format ?? "png");
        using var delivery = CreateClient(Assets);
        var remaining = ImageLimit;
        foreach (var image in result.Data!)
        {
#pragma warning disable CS0618 // Legacy upstream URLs are converted to inline images without credentials.
            if (string.IsNullOrWhiteSpace(image.B64Json) && image.Url is { } url)
            {
                var formatter = result.OutputFormat is "jpg" ? "jpeg" : result.OutputFormat;
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, $"image/{formatter}", remaining, ct);
                if (data.Length == 0 || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("AIHubMix returned no image content.");
                image.B64Json = data;
                result.OutputFormat = mime[6..];
                remaining -= (data.Length / 4 * 3) - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
            }
            image.Url = null;
#pragma warning restore CS0618
        }
        return result;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, JsonElement>(client, ImagePath,
            ImagePayload(request, stream: true), Bearer(ApiKey()), headers, Json,
            part => String(part, "type") is "image_generation.completed" or "error", ct)) yield return part;
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json);
        foreach (var name in fields.Keys.Where(name => name.Equals("image", StringComparison.OrdinalIgnoreCase)
            || name.Equals("image[]", StringComparison.OrdinalIgnoreCase) || name.Equals("images", StringComparison.OrdinalIgnoreCase)
            || name.Equals("mask", StringComparison.OrdinalIgnoreCase) || name.Equals("mask[]", StringComparison.OrdinalIgnoreCase)
            || name.Equals("stream", StringComparison.OrdinalIgnoreCase) || name.Equals("partial_images", StringComparison.OrdinalIgnoreCase)
            || name.Equals("response_format", StringComparison.OrdinalIgnoreCase)).ToArray())
            fields.Remove(name);

        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(fields));
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image", file);
        foreach (var image in request.Images ?? []) AddDataImage(form, "image", image.ImageUrl);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        else if (request.Mask is { } reference) AddDataImage(form, "mask", reference.ImageUrl);
        using var client = CreateClient();
        var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/edits", form, "Bearer", ApiKey(), headers, ct);
        return await ReadImagesAsync(body, request.OutputFormat, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), edit: true, ct);

    private static Dictionary<string, JsonElement> ImagePayload(OpenAIImageGenerationRequest request, bool stream)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream);
        NativeMediaOptions.Set(payload, "response_format", "b64_json");
        if (!stream) payload.Remove("partial_images");
        return payload;
    }
}
