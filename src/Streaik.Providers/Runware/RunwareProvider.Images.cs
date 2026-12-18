using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Runware;

internal sealed partial class RunwareProvider : IImageProvider, IStreamingImagesProvider
{
    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.OutputFormat, request.OutputCompression,
            request.ResponseFormat == "url" && request.Stream != true, request.AdditionalProperties, [], null, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var files = new List<string>();
        foreach (var image in request.Images ?? []) files.Add(ImageInput(image));
        foreach (var file in request.ImageFiles ?? []) files.Add(await ImageInputAsync(file, ct));
        var mask = request.MaskFile is { } upload ? await ImageInputAsync(upload, ct) : request.Mask is { } reference ? ImageInput(reference) : null;
        if (files.Count == 0) throw new ProviderRequestException("Runware image edits require an image.");
        return await ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.OutputFormat, request.OutputCompression,
            false, request.AdditionalProperties, files, mask, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        request.Stream = true;
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data ?? []) yield return CompletedImage(result, false, image.B64Json!);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var image in result.Data ?? []) yield return CompletedImage(result, true, image.B64Json!);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, int? count, string? format, int? quality,
        bool returnUrl, Dictionary<string, JsonElement>? options, IReadOnlyList<string> files, string? mask,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Runware images require a prompt.");
        var id = Guid.NewGuid();
        var body = Inference(Read(Id, options, Controls, legacyMetadata: true), "imageInference", id, model);
        Set(body, "positivePrompt", prompt);
        Put(body, "numberResults", count);
        if (format is { Length: > 0 }) Set(body, "outputFormat", format.Equals("jpeg", StringComparison.OrdinalIgnoreCase) ? "JPG" : format.ToUpperInvariant());
        Put(body, "outputQuality", quality);
        if (returnUrl) Set(body, "outputType", "URL");
        var hasAspectRatio = body.Remove("aspect_ratio"); // The image API uses pixel dimensions, not the SDK ratio hint.
        Dimensions(body, size);
        if (body.Remove("bfl", out var bfl) && model.StartsWith("bfl:", StringComparison.OrdinalIgnoreCase)
            && Property(Option(body, "providerSettings"), "bfl").ValueKind == JsonValueKind.Undefined)
            PutNested(body, "providerSettings", "bfl", bfl);
        MapImageInputs(body, model.ToLowerInvariant(), files, mask);
        var key = ApiKey();
        var result = await CompletedAsync(body, id, "image", key, headers, ct);
        var mime = TextOption(body, "outputFormat")?.ToUpperInvariant() switch { "JPG" or "JPEG" => "image/jpeg", "WEBP" => "image/webp", _ => "image/png" };
        using var assets = CreateClient(Assets);
        var images = new List<OpenAIImageData>();
        var remaining = ImageLimit;
        foreach (var row in Rows(result, "data", id))
        {
#pragma warning disable CS0618 // The existing image response permits a URL when explicitly requested.
            if (returnUrl && String(row, "imageURL") is { Length: > 0 } url)
                images.Add(new() { Url = PublicMediaDelivery.RequirePublicHttpsUri(url).AbsoluteUri });
#pragma warning restore CS0618
            else if (Asset(row, "image") is { } asset && !returnUrl)
            {
                var inline = await InlineAsync(assets, asset, mime, remaining, ct);
                images.Add(new() { B64Json = inline.Data });
                remaining -= inline.Bytes;
                mime = inline.Mime;
            }
        }
        if (images.Count == 0) throw new JsonException("Runware returned no images in the requested format.");
        var metadata = Metadata("providerMetadata", Metadata(Id, Safe(result, key)));
        if (hasAspectRatio && size is null or "auto") metadata["warnings"] = JsonSerializer.SerializeToElement(new[] { new { type = "unsupported", feature = "aspectRatio" } }, Json);
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = images, OutputFormat = mime.Split('/')[1],
            AdditionalProperties = metadata };
    }

    private static void MapImageInputs(Dictionary<string, JsonElement> body, string model, IReadOnlyList<string> files, string? mask)
    {
        if (model is "bfl:1@2" or "bfl:1@3") { body.Remove("width"); body.Remove("height"); }
        if (model is "bfl:2@1" or "bfl:2@2") return;
        Put(body, "maskImage", mask);
        if (files.Count == 0 || model is "bria:10@1" or "ideogram:4@1") return;
        if (model == "bria:20@1") PutNested(body, "inputs", "image", files[0]);
        else if (model.StartsWith("runway:", StringComparison.Ordinal))
            PutNested(body, "inputs", "referenceImages", files.Select((image, index) => new { image, tag = $"img{index + 1}" }).ToArray());
        else if (model.StartsWith("sourceful:", StringComparison.Ordinal))
            PutNested(body, "inputs", model.StartsWith("sourceful:1@", StringComparison.Ordinal) ? "references" : "referenceImages", files);
        else if (model.StartsWith("midjourney:", StringComparison.Ordinal) || model is "klingai:kling-image@o1" or "prunaai:2@1" or "bytedance:seedream@4.5")
            PutNested(body, "inputs", "referenceImages", files);
        else if (model == "ideogram:4@2") Set(body, "referenceImages", new[] { files[0] });
        else if (model is "vidu:q1@image" or "bytedance:4@1" or "bytedance:5@0" or "runware:400@1"
            || model.StartsWith("bfl:", StringComparison.Ordinal) && model is not ("bfl:1@2" or "bfl:1@3"))
        {
            if (model == "bytedance:4@1" && files.Count != 1) throw new ProviderRequestException("Runware SeedEdit requires exactly one image.");
            Set(body, "referenceImages", files);
        }
        else if (files.Count == 1) Set(body, "seedImage", files[0]);
        else
        {
            // Unrecognized edit models get the first seed, and retain every additional reference.
            Set(body, "seedImage", files[0]);
            Set(body, "referenceImages", files);
        }
    }

    private static string ImageInput(OpenAIImageReference reference)
        => reference.ImageUrl switch
        {
            { } value when value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) => value,
            { } value => PublicMediaDelivery.RequirePublicHttpsUri(value).AbsoluteUri,
            _ => throw new ProviderRequestException("Runware requires an image URL or inline data; use native options for a Runware asset ID.")
        };

    private static async Task<string> ImageInputAsync(IFormFile upload, CancellationToken ct)
    {
        if (!upload.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(upload.ContentType, out _))
            throw new ProviderRequestException("Runware requires an image upload.", 415);
        await using var stream = upload.OpenReadStream();
        return $"data:{upload.ContentType};base64,{await BoundedBase64Async(stream, ImageLimit, ct)}";
    }
}
