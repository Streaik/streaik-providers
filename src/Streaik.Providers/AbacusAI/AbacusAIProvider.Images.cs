using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AbacusAI;

internal sealed partial class AbacusAIProvider : IImageProvider
{
    private static readonly string[] ImageConfigFields = ["background", "moderation", "output_compression", "output_format", "quality", "style", "input_fidelity", "aspect_ratio", "seed"];

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunImageAsync(request.Model, request.Prompt, request.N, request.Size, request.Stream, request.PartialImages,
            ToObject(request), request.AdditionalProperties, [], headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NoImageStream(request.Stream, request.PartialImages);
        if (request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("AbacusAI requires a model-specific mask in image_config; it does not support a common mask field.", 422);
        var inputs = new List<string>();
        foreach (var image in request.Images ?? [])
            inputs.Add(image.ImageUrl is { Length: > 0 } url ? url : throw new ProviderRequestException("AbacusAI image edits require image_url, not file_id.", 422));
        foreach (var file in request.ImageFiles ?? [])
        {
            if (file.ContentType is not { } mime || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("AbacusAI requires an image upload.", 415);
            await using var input = file.OpenReadStream();
            inputs.Add($"data:{mime};base64,{await BoundedBase64Async(input, MediaLimit, ct)}");
        }
        if (inputs.Count == 0) throw new ProviderRequestException("AbacusAI image edits require an image.");
        return await RunImageAsync(request.Model, request.Prompt, request.N, request.Size, request.Stream, request.PartialImages,
            ToObject(request), request.AdditionalProperties, inputs, headers, ct);
    }

    private async Task<OpenAIImagesResponse> RunImageAsync(string model, string prompt, int? count, string? size, bool? stream, int? partialImages,
        JsonObject common, Dictionary<string, JsonElement>? additional, IReadOnlyList<string> inputs,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NoImageStream(stream, partialImages);
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("AbacusAI images require a prompt.");
        if (count is < 1 or > 4) throw new ProviderRequestException("AbacusAI supports 1–4 images.");
        var options = MediaOptions(additional, "prompt", "n", "size", "partial_images", "response_format", "images", "mask");
        var content = new List<object> { new { type = "text", text = prompt } };
        content.AddRange(inputs.Select(url => new { type = "image_url", image_url = new { url } }));
        var payload = MediaPayload(model, new[] { new { role = "user", content } });
        var config = new JsonObject { ["prompt"] = prompt };
        if (size is not null) config["size"] = size;
        var warnings = new List<object>();
        var single = model is "flux_kontext_edit" or "gpt_image15_edit" or "imagine_art" or "magnific" or "midjourney";
        if (count is { } n)
        {
            if (!single) config["num_images"] = n;
            else if (n != 1) warnings.Add(new { type = "unsupported", feature = "n", message = $"{model} returns one image." });
        }
        foreach (var name in ImageConfigFields)
        {
            if (common[name] is { } value) config[name] = value.DeepClone();
            if (options.Remove(name, out var native) && native is not null) config[name] = native;
        }
        if (options["image_config"] is not (null or JsonObject)) throw new ProviderRequestException("AbacusAI image_config must be an object.");
        payload["image_config"] = config;
        Merge(payload, options);
        payload["modalities"] = new JsonArray("image");
        var (raw, upstream) = await SendMediaAsync(payload, headers, ct);
        var images = Property(MediaMessage(raw), "images");
        if (images.ValueKind != JsonValueKind.Array || images.GetArrayLength() is < 1 or > 4) throw new JsonException("AbacusAI returned no usable images.");
        using var assets = CreateClient(AssetClient);
        var output = new List<OpenAIImageData>();
        var formats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in images.EnumerateArray())
        {
            var url = String(Property(image, "image_url"), "url");
            if (String(image, "type") != "image_url" || string.IsNullOrWhiteSpace(url)) throw new JsonException("Invalid AbacusAI output image.");
            var data = url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? InlineImage(url)
                : await PublicMediaDelivery.DownloadAsync(assets, url, "image/png", MediaLimit, ct);
            output.Add(new() { B64Json = data.Data });
            formats.Add(data.Mime);
        }
        var usage = Property(raw, "usage");
        var extensions = new Dictionary<string, JsonElement> { ["providerMetadata"] = JsonSerializer.SerializeToElement(MediaMetadata(raw, upstream), Json) };
        if (warnings.Count != 0) extensions["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        var outputFormat = formats.Count == 1 ? formats.Single().ToLowerInvariant() switch
        {
            "image/png" => "png", "image/jpeg" => "jpeg", "image/webp" => "webp", "image/gif" => "gif", _ => null
        } : null;
        return new() { Created = new DateTimeOffset(Timestamp(raw)).ToUnixTimeSeconds(), Data = output, OutputFormat = outputFormat,
            Usage = usage.ValueKind != JsonValueKind.Object ? null : new() { InputTokens = TokenCount(usage, "prompt_tokens"),
                OutputTokens = TokenCount(usage, "completion_tokens"), TotalTokens = TokenCount(usage, "total_tokens") }, AdditionalProperties = extensions };
    }

    private static (string Data, string Mime) InlineImage(string url)
    {
        var comma = url.IndexOf(',');
        if (comma is < 18 or > 128 || !url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || !url[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            throw new JsonException("AbacusAI returned an invalid image data URL.");
        return (Convert.ToBase64String(Decode(url[(comma + 1)..])), url[5..(comma - 7)]);
    }

    private static void NoImageStream(bool? stream, int? partialImages)
    {
        if (stream == true || partialImages is > 0) throw new ProviderRequestException("AbacusAI does not support progressive image streaming.", 422);
    }
}
