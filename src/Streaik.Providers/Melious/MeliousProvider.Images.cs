using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Melious;

internal sealed partial class MeliousProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "prompt", "stream", "partial_images", "response_format", "output_compression" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is null or "model")
                model.Type = IsTranscriptionModel(model.Id) ? "transcription"
                    : IsImageName(model.Id) ? "image"
                    : model.Id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";
            yield return model;
        }
    }

    private static bool IsImageName(string model) => model.Contains("flux", StringComparison.OrdinalIgnoreCase)
        || model.Contains("stable-diffusion", StringComparison.OrdinalIgnoreCase)
        || model.Contains("image", StringComparison.OrdinalIgnoreCase);

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        await foreach (var entry in ListModelsAsync(ct))
            if (entry.Id == model && entry.Type == "image") return true;
        return false;
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ResponseFormat is { } format && !format.Equals("b64_json", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Melious supports only b64_json image output.", 422);
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls, legacyMetadata: true);
        AddImageFields(fields, request.N, request.Size, request.Quality, request.OutputFormat, request.OutputCompression, request.User);
        if (request.Style is { } style) NativeMediaOptions.Set(fields, "style", style);
        return GenerateAsync(request.Model, request.Prompt, fields, headers, ct);
    }

    // The generation API supports model-specific image references; Melious has no native edits endpoint.
    public async Task<OpenAIImagesResponse> GenerateWithReferencesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls, legacyMetadata: true);
        AddImageFields(fields, request.N, request.Size, request.Quality, request.OutputFormat, request.OutputCompression, request.User);
        var images = new List<string>();
        foreach (var image in request.Images ?? [])
            images.Add(Reference(image.ImageUrl ?? throw new ProviderRequestException("Melious image references require an image URL or inline data.", 422)));
        foreach (var file in request.ImageFiles ?? []) images.Add(Reference(await CompatibleImageGeneration.DataImageAsync(file, ct)));
        if (images.Count > 0) NativeMediaOptions.Set(fields, "input_images", images);
        var result = await GenerateAsync(request.Model, request.Prompt, fields, headers, ct);
        if (request.Mask is not null || request.MaskFile is not null)
            result.AdditionalProperties!["warnings"] = JsonSerializer.SerializeToElement(new[] { new { type = "unsupported", feature = "mask" } }, Json);
        return result;
    }

    private static string Reference(string value)
    {
        if (!value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return value;
        var comma = value.IndexOf(',');
        if (!value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || comma < 12
            || !value.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
            || !Base64.IsValid(value.AsSpan(comma + 1), out var length) || length == 0)
            throw new ProviderRequestException("Melious requires a valid base64 image reference.");
        return value[(comma + 1)..];
    }

    private static void AddImageFields(Dictionary<string, JsonElement> fields, int? count, string? size, string? quality,
        string? outputFormat, int? compression, string? user)
    {
        if (count is < 1 or > 10) throw new ProviderRequestException("Melious image count must be between 1 and 10.");
        if (count is { } n) NativeMediaOptions.Set(fields, "n", n);
        if (size is not null) NativeMediaOptions.Set(fields, "size", size);
        if (quality is not null) NativeMediaOptions.Set(fields, "quality", quality);
        if (outputFormat is not null) NativeMediaOptions.Set(fields, "output_format", outputFormat);
        if (compression is { } outputQuality) NativeMediaOptions.Set(fields, "output_quality", outputQuality);
        if (user is not null) NativeMediaOptions.Set(fields, "user", user);
    }

    private async Task<OpenAIImagesResponse> GenerateAsync(string model, string prompt, Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Melious requires an image model and prompt.");
        NativeMediaOptions.Set(fields, "model", model);
        NativeMediaOptions.Set(fields, "prompt", prompt);
        NativeMediaOptions.Set(fields, "response_format", "b64_json");
        var key = ApiKey();
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, "images/generations", fields, Bearer(key), headers, Json, ct);
        var raw = NativeMediaOptions.SafeResult(body, key);
        var format = fields.GetValueOrDefault("output_format");
        var result = CompatibleImageGeneration.ReadInlineResult(raw, Id, format.ValueKind == JsonValueKind.String ? format.GetString()! : "png");
        if (result.Data is not { Count: <= 10 }) throw new JsonException("Melious returned too many images.");
        var remaining = 20 * 1024 * 1024;
        foreach (var image in result.Data)
            if (!Base64.IsValid(image.B64Json.AsSpan(), out var length) || length <= 0 || (remaining -= length) < 0)
                throw new JsonException("Melious returned invalid or oversized image data.");
        return result;
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Melious does not have a native image edits endpoint.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Melious does not have a native image edits endpoint.", 422);
}
