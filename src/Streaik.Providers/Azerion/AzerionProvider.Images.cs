using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AzerionProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "size", "response_format", "stream", "partial_images", "images", "image[]", "files", "mask", "mask[]", "aspect_ratio", "n"
    };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendImageAsync(request.Model, request.Prompt, request.Size, request.Style, request.OutputFormat, request.AdditionalProperties,
            [], false, request.N, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var images = new List<string>();
        foreach (var file in request.ImageFiles ?? []) images.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
        foreach (var image in request.Images ?? []) images.Add(image.ImageUrl ?? throw new ProviderRequestException("Azerion requires an image URL or uploaded image, not a file ID."));
        if (images.Count == 0) throw new ProviderRequestException("Azerion image editing requires at least one image.");
        return await SendImageAsync(request.Model, request.Prompt, request.Size, null, request.OutputFormat, request.AdditionalProperties,
            images, request.Mask is not null || request.MaskFile is not null, request.N, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private async Task<OpenAIImagesResponse> SendImageAsync(string model, string prompt, string? size, string? style, string? format,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyList<string> images, bool hasMask, int? count,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.Read(Id, options, ImageControls);
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "prompt", prompt);
        NativeMediaOptions.Set(payload, "response_format", "b64_json");
        if (size is not null) NativeMediaOptions.Set(payload, "size", size);
        if (style is not null) NativeMediaOptions.Set(payload, "style", style);
        if (images.Count > 0) NativeMediaOptions.Set<object>(payload, "image", images.Count == 1 ? images[0] : images);
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, "images/generations", payload, ChatAuth(), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadInlineResult(body, Id, format ?? "png");
        result.Size ??= size;
        var warnings = new List<object>();
        if (hasMask) warnings.Add(new { type = "unsupported", feature = "mask" });
        if (count is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (options?.ContainsKey("aspect_ratio") == true) warnings.Add(new { type = "unsupported", feature = "aspectRatio" });
        if (warnings.Count > 0) (result.AdditionalProperties ??= [])["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        return result;
    }
}
