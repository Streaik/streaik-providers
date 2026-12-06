using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class EverypixelLabsProvider : IImageModelRoutingProvider, IStreamingImagesProvider
{
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "image_urls", "n", "mask", "stream", "partial_images", "response_format", "output_format", "output_compression" };

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        await foreach (var entry in ListModelsAsync(ct))
            if (entry.Id == model) return entry.Type == "image";
        return false;
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, [], [], false, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, request.Images ?? [],
            request.ImageFiles ?? [], request.Mask is not null || request.MaskFile is not null, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageEvents(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageEvents(EditImageAsync(request, headers, ct), true, ct);

    private static async IAsyncEnumerable<JsonElement> ImageEvents(Task<OpenAIImagesResponse> task, bool edit, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await task;
        foreach (var image in result.Data ?? [])
        {
            ct.ThrowIfCancellationRequested();
            yield return CompletedImage(new() { Data = [image], Created = result.Created, Size = result.Size,
                OutputFormat = result.OutputFormat, AdditionalProperties = result.AdditionalProperties }, edit);
        }
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string model, string? prompt, string? size, int? count,
        Dictionary<string, JsonElement>? options, OpenAIImageReference[] images, IFormFile[] files, bool hasMask,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("EverypixelLabs images require a prompt.");
        var payload = Read(Id, options, ImageFields);
        Set(payload, "model", model);
        Set(payload, "prompt", prompt);
        var aspect = payload.Remove("aspect_ratio", out var ratio) && ratio.ValueKind == JsonValueKind.String ? ratio.GetString() : null;
        var mappedSize = (aspect ?? size)?.Trim().ToLowerInvariant() switch
        {
            "1:1" or "1024x1024" => "square",
            "2:3" or "1024x1536" => "portrait_3_2",
            "3:4" => "portrait_4_3",
            "9:16" => "portrait_16_9",
            "3:2" or "1536x1024" => "landscape_3_2",
            "4:3" => "landscape_4_3",
            "16:9" => "landscape_16_9",
            null or "" or "auto" => null,
            var value => value
        };
        if (mappedSize is not null) Set(payload, "image_size", mappedSize);
        var references = new List<string>();
        foreach (var image in images)
        {
            if (image.FileId is not null) throw new ProviderRequestException("EverypixelLabs does not accept OpenAI file IDs.", 422);
            references.Add(MediaInput(image.ImageUrl, "image/png"));
        }
        var remaining = ImageLimit;
        foreach (var file in files)
        {
            await using var input = file.OpenReadStream();
            var data = await BoundedBase64Async(input, remaining, ct);
            remaining -= ByteLength(data);
            references.Add(MediaInput(data, string.IsNullOrWhiteSpace(file.ContentType) ? "image/png" : file.ContentType.Split(';')[0]));
        }
        if (references.Count > 0) Set(payload, "image_urls", references);
        var (started, final) = await RunAsync(references.Count == 0 ? "image_generate" : "image_edit", payload, headers, ct);
        using var delivery = clients.CreateClient(Assets);
        var output = new List<OpenAIImageData>();
        remaining = ImageLimit;
        string? outputFormat = null;
        foreach (var uri in OutputUrls(final))
        {
            var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
                { ".jpeg" or ".jpg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/png" };
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, uri.AbsoluteUri, fallback, remaining, ct);
            remaining -= ByteLength(data);
            outputFormat ??= mime[6..];
            output.Add(new() { B64Json = data });
        }
        if (output.Count == 0) throw new JsonException("EverypixelLabs returned no image output.");
        var warnings = new List<object>();
        if (count is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (hasMask) warnings.Add(new { type = "unsupported", feature = "mask" });
        var extensions = new Dictionary<string, JsonElement> { ["providerMetadata"] = JsonSerializer.SerializeToElement(TaskMetadata(started.Id!, final, started), Json) };
        if (warnings.Count > 0) extensions["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = output, OutputFormat = outputFormat, Size = size, AdditionalProperties = extensions };
    }

    private static int ByteLength(string data) => data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
}
