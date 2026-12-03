using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ApertisProvider : IImageModelRoutingProvider, IStreamingImagesProvider
{
    private static bool IsImage(string model) => model.Contains("image", StringComparison.OrdinalIgnoreCase) && !model.Contains("vision", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("dall-e", StringComparison.OrdinalIgnoreCase) || model.StartsWith("flux", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("imagen", StringComparison.OrdinalIgnoreCase) || model.StartsWith("midjourney", StringComparison.OrdinalIgnoreCase);

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImage(model[(model.LastIndexOf('/') + 1)..]));

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json);
        body.Remove("stream");
        body.Remove("partial_images");
        return ReadImagesAsync("v1/images/generations", JsonContent.Create(body, options: Json), request.OutputFormat, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json);
        fields.Remove("stream");
        fields.Remove("partial_images");
        if (request.ImageFiles is { Length: > 0 } || request.MaskFile is not null
            || request.Images?.Any(image => image.ImageUrl?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true) == true)
        {
            using var form = ImageMultipart(request, inlineReferences: true, "image", "mask");
            foreach (var name in new[] { "model", "prompt", "size", "quality", "n", "response_format", "output_format", "background", "input_fidelity", "user" }) fields.Remove(name);
            fields.Remove("image"); fields.Remove("images"); fields.Remove("mask");
            AddFields(form, ToObject(fields));
            return await ReadImagesAsync("v1/images/edits", form, request.OutputFormat, headers, ct);
        }
        return await ReadImagesAsync("v1/images/edits", JsonContent.Create(fields, options: Json), request.OutputFormat, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ReadImagesAsync(string path, HttpContent content, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        using (var client = CreateClient())
        {
            var key = ApiKey();
            var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
            var result = CompatibleImageGeneration.ReadResult(raw, Id, format ?? "png");
            result.AdditionalProperties!["providerMetadata"] = NativeMediaOptions.SafeResult(result.AdditionalProperties["providerMetadata"], key);
            return result;
        }
    }

    // SDK and chat image contracts carry bytes; native OpenAI JSON can still return URLs.
    internal async Task InlineImagesAsync(OpenAIImagesResponse result, CancellationToken ct)
    {
        using var delivery = CreateClient(Delivery);
        foreach (var image in result.Data ?? [])
        {
#pragma warning disable CS0618 // Legacy upstream URL output.
            if (!string.IsNullOrEmpty(image.B64Json) || image.Url is not { Length: > 0 } url) continue;
#pragma warning restore CS0618
            if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                var comma = url.IndexOf(',');
                if (comma is < 13 or > 64 || !url[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) || comma == url.Length - 1)
                    throw new JsonException("Invalid Apertis image data URL.");
                image.B64Json = url[(comma + 1)..];
                result.OutputFormat = url[11..(comma - 7)].ToLowerInvariant();
                continue;
            }
            var fallback = result.OutputFormat switch { "jpg" => "jpeg", { } format => format, _ => "png" };
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, $"image/{fallback}", 20 * 1024 * 1024, ct);
            if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Apertis returned a non-image asset.");
            image.B64Json = data;
            result.OutputFormat = mime[6..].ToLowerInvariant();
        }
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompleteImagesAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompleteImagesAsync(EditImageAsync(request, headers, ct), true, ct);

    private async IAsyncEnumerable<JsonElement> CompleteImagesAsync(Task<OpenAIImagesResponse> pending, bool edit, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await pending;
        await InlineImagesAsync(result, ct);
        foreach (var image in result.Data ?? [])
        {
            ct.ThrowIfCancellationRequested();
            yield return NativeMediaOptions.CompletedImage(new() { Data = [image], Created = result.Created,
                OutputFormat = result.OutputFormat, Background = result.Background, Quality = result.Quality, Size = result.Size,
                Usage = result.Usage, AdditionalProperties = result.AdditionalProperties }, edit);
        }
    }
}
