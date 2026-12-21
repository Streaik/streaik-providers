using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Routeway;

internal sealed partial class RoutewayProvider : IImageProvider, IStreamingImagesProvider
{
    private static readonly HashSet<string> ImageOverrides = new(StringComparer.Ordinal) { "output_format", "quality", "background" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, ApiKey(), request, headers, ct, scopedOverrides: ImageOverrides);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        const int uploadLimit = 25 * 1024 * 1024;
        var images = new List<string>();
        foreach (var file in request.ImageFiles ?? [])
        {
            await using var stream = file.OpenReadStream();
            images.Add(await BoundedBase64Async(stream, uploadLimit, ct));
        }
        foreach (var image in request.Images ?? []) images.Add(InlineImage(image.ImageUrl));
        if (images.Count == 0) throw new ProviderRequestException("Routeway image edits require an input image.");

        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: ImageOverrides);
        body.Remove("stream"); body.Remove("partial_images"); body.Remove("mask");
        NativeMediaOptions.Set(body, "response_format", "b64_json");
        NativeMediaOptions.Set(body, "images", images);
        if (request.MaskFile is { } mask)
        {
            await using var stream = mask.OpenReadStream();
            NativeMediaOptions.Set(body, "mask", await BoundedBase64Async(stream, uploadLimit, ct));
        }
        else if (request.Mask is { } reference) NativeMediaOptions.Set(body, "mask", InlineImage(reference.ImageUrl));

        var key = ApiKey();
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "images/edits", body, Bearer(key), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, StringValue(body, "output_format") ?? "png", wrapProviderMetadata: true);
        using var delivery = CreateClient(Assets);
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        return result;
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static string InlineImage(string? value)
    {
        if (value is null) throw new ProviderRequestException("Routeway requires inline image data, not a file ID.", 422);
        var base64 = value.AsSpan();
        if (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && value.IndexOf(',') is > 0 and var comma
            && base64[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) base64 = base64[(comma + 1)..];
        if (base64.IsEmpty || !System.Buffers.Text.Base64.IsValid(base64))
            throw new ProviderRequestException("Routeway requires a base64-encoded image, not a remote URL.", 422);
        return base64.ToString();
    }

    private static string? StringValue(IReadOnlyDictionary<string, JsonElement> body, string name)
        => body.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
