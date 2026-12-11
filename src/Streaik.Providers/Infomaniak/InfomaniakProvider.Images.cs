using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Infomaniak;

internal sealed partial class InfomaniakProvider
{
    private const int InlineImageLimit = 16 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "image", "images", "files", "mask", "stream", "partial_images", "response_format", "product_id" };

    private static bool IsPhotoMaker(string model) => model.Contains("photomaker", StringComparison.OrdinalIgnoreCase);

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (IsPhotoMaker(request.Model)) throw new ProviderRequestException("Infomaniak PhotoMaker requires source images. Use the image edit endpoint.", 422);
        return ImageAsync(request.Model, request.Prompt, request.N, request.Size, request.Quality, request.Style,
            request.ResponseFormat, request.AdditionalProperties, [], headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsPhotoMaker(request.Model)) throw new ProviderRequestException("Only Infomaniak PhotoMaker accepts source images.", 422);
        if (request.Mask is not null || request.MaskFile is not null) throw new ProviderRequestException("Infomaniak PhotoMaker does not support masks.", 422);
        var images = new List<string>();
        foreach (var file in request.ImageFiles ?? [])
        {
            await using var stream = file.OpenReadStream();
            images.Add(await BoundedBase64Async(stream, InlineImageLimit, ct));
        }
        foreach (var image in request.Images ?? [])
        {
            if (image.FileId is not null || image.ImageUrl is not { } url)
                throw new ProviderRequestException("Infomaniak PhotoMaker requires uploaded files or inline images.", 422);
            using var form = new MultipartFormDataContent();
            if (url.Length > ((InlineImageLimit + 2) / 3) * 4 + 64) throw new ProviderRequestException("Image exceeds the inline size limit.", 413);
            AddDataImage(form, "image", url);
            await using var input = await form.Single().ReadAsStreamAsync(ct);
            images.Add(await BoundedBase64Async(input, InlineImageLimit, ct));
        }
        if (images.Count == 0) throw new ProviderRequestException("Infomaniak PhotoMaker requires at least one source image.", 422);
        return await ImageAsync(request.Model, request.Prompt, request.N, request.Size, request.Quality, null,
            null, request.AdditionalProperties, images, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data ?? []) yield return CompletedImage(result, false, image.B64Json!);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var image in result.Data ?? []) yield return CompletedImage(result, true, image.B64Json!);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, int? n, string? size, string? quality, string? style,
        string? format, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyList<string> sources,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt) || n is < 1) throw new ProviderRequestException("Infomaniak requires an image prompt and a positive image count.");
        if (format is not (null or "b64_json")) throw new ProviderRequestException("Infomaniak returns base64 images only.", 422);
        var photoMaker = sources.Count != 0;
        var fields = Read(Id, options, ImageControls);
        Set(fields, "prompt", prompt);
        Set(fields, "response_format", "b64_json");
        if (photoMaker) Set(fields, "images", sources);
        else Set(fields, "model", model);
        if (n is { } count) Set(fields, "n", count);
        if (!string.IsNullOrWhiteSpace(size)) Set(fields, "size", size.Replace(':', 'x'));
        if (!string.IsNullOrWhiteSpace(quality)) Set(fields, "quality", quality);
        if (!string.IsNullOrWhiteSpace(style)) Set(fields, "style", style);

        var key = ApiKey();
        using var client = CreateClient();
        var product = await ProductAsync(client, key, ct);
        var suffix = photoMaker ? "images/generations/photo_maker" : "openai/images/generations";
        var body = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, $"1/ai/{product}/{suffix}", fields, Bearer(key), headers, Json, ct);
        var images = new List<OpenAIImageData>();
        foreach (var image in Array(Property(body, "data")))
            if (String(image, "b64_json") is { Length: > 0 } base64 && !string.IsNullOrWhiteSpace(base64))
                images.Add(new() { B64Json = base64, RevisedPrompt = String(image, "revised_prompt") });
        if (images.Count == 0) throw new JsonException("Infomaniak returned no images.");

        var raw = SafeMediaResult(body, key, images.Select(image => image.B64Json!).Concat(sources));
        return new() { Created = ProviderModelJson.ReadCreated(body) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Data = images, OutputFormat = String(raw, "output_format") ?? "png", Size = String(raw, "size") ?? size,
            Usage = Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage.Deserialize<OpenAIImageUsage>(Json) : null,
            AdditionalProperties = NativeTextTask.Metadata(Id, raw) };
    }
}
