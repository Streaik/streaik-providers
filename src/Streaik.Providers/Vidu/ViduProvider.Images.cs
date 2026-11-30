using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ViduProvider
{
    private static readonly HashSet<string> ImageReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "stream", "response_format", "partial_images", "files", "images", "mask" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CreateImageAsync(request.Model, request.Prompt, [], request.N, request.Size, false, request.AdditionalProperties, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if ((request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0) is < 1 or > 7)
            throw new ProviderRequestException("Vidu image edits require one to seven reference images.", 422);
        var images = (request.Images ?? []).Select(image => InputReference(image.ImageUrl, "image")).ToList();
        foreach (var file in request.ImageFiles ?? [])
        {
            if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(file.ContentType, out var type) ||
                type.MediaType is not { } mime || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Vidu expects an image upload.", 415);
            await using var input = file.OpenReadStream();
            images.Add($"data:{mime};base64,{await BoundedBase64Async(input, InlineLimit, ct)}");
        }
        return await CreateImageAsync(request.Model, request.Prompt, images, request.N, request.Size,
            request.Mask is not null || request.MaskFile is not null, request.AdditionalProperties, headers, ct);
    }

    // Vidu does not stream intermediate images. Expose the completed event with its metadata.
    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeMediaOptions.CompletedImage(await GenerateImageAsync(request, headers, ct), edit: false);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeMediaOptions.CompletedImage(await EditImageAsync(request, headers, ct), edit: true);
    }

    private async Task<OpenAIImagesResponse> CreateImageAsync(string model, string prompt, IReadOnlyCollection<string> images, int? n, string? size,
        bool hasMask, Dictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        model = model.ToLowerInvariant();
        if (model is not ("viduq1" or "viduq2")) throw new ProviderRequestException("Unsupported Vidu image model.", 422);
        if (model == "viduq1" && images.Count == 0) throw new ProviderRequestException("Vidu Q1 requires a reference image.", 422);
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Vidu requires an image prompt.");
        if (n is not (null or 1)) throw new ProviderRequestException("Vidu returns one image per request.", 422);
        var warnings = new List<object>();
        if (hasMask) warnings.Add(Unsupported("mask"));
        if (!string.IsNullOrWhiteSpace(size)) warnings.Add(Unsupported("size"));
        var body = Payload(NativeMediaOptions.Read(Id, options, ImageReserved));
        body["model"] = model;
        body["prompt"] = prompt;
        if (images.Count > 0) body["images"] = JsonSerializer.SerializeToNode(images, Json);
        var completed = await RunTaskAsync("reference2image", body, headers, ct);
        var (data, mime) = await DownloadAsync(FirstCreation(completed), "image/png", InlineLimit, ct);
        return new()
        {
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = [new() { B64Json = data }],
            OutputFormat = mime switch { "image/svg+xml" => "svg", _ => mime[6..] },
            AdditionalProperties = new()
            {
                ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, completed), Json),
                ["warnings"] = JsonSerializer.SerializeToElement(warnings, Json)
            }
        };
    }
}
