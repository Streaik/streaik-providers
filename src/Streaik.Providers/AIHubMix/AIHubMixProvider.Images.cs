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
        var result = CompatibleImageGeneration.ReadResult(body, Id, request.OutputFormat ?? "png");
        using var delivery = CreateClient(Assets);
        var remaining = ImageLimit;
        foreach (var image in result.Data!)
        {
#pragma warning disable CS0618 // Legacy upstream URLs are converted to inline images without credentials.
            if (string.IsNullOrWhiteSpace(image.B64Json) && image.Url is { } url)
            {
                var format = result.OutputFormat is "jpg" ? "jpeg" : result.OutputFormat;
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, $"image/{format}", remaining, ct);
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

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("AIHubMix does not support an image editing endpoint.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("AIHubMix does not support an image editing endpoint.", 422);

    private static Dictionary<string, JsonElement> ImagePayload(OpenAIImageGenerationRequest request, bool stream)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream);
        NativeMediaOptions.Set(payload, "response_format", "b64_json");
        if (!stream) payload.Remove("partial_images");
        return payload;
    }
}
