using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.SenseNova;

internal sealed partial class SenseNovaProvider
{
    private static readonly HashSet<string> ResponseFormatOverride = new(StringComparer.Ordinal) { "response_format" };
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "mask", "image", "images", "partial_images"
    };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendImagesAsync("images/generations", ImagePayload(request, request.ResponseFormat is null), headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImagePayload(request);
        if (request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("SenseNova does not support mask-based editing.", 422);

        var images = new List<OpenAIImageReference>();
        foreach (var image in request.Images ?? [])
        {
            if (image.FileId is not null || string.IsNullOrWhiteSpace(image.ImageUrl))
                throw new ProviderRequestException("SenseNova requires an image URL or uploaded image, not a file ID.");
            images.Add(new() { ImageUrl = NormalizeImage(image.ImageUrl) });
        }
        foreach (var file in request.ImageFiles ?? [])
            images.Add(new() { ImageUrl = await CompatibleImageGeneration.DataImageAsync(file, ct) });
        if (images.Count == 0) throw new ProviderRequestException("SenseNova editing requires at least one input image.");
        NativeMediaOptions.Set(payload, "images", images);
        return await SendImagesAsync("images/edits", payload, headers, ct);
    }

    private static Dictionary<string, JsonElement> ImagePayload<T>(T request, bool allowScopedResponseFormat = false)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, false, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: allowScopedResponseFormat ? ResponseFormatOverride : null);
        if (payload.Any(field => field.Key.Equals("mask", StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind != JsonValueKind.Null))
            throw new ProviderRequestException("SenseNova does not support mask-based editing.", 422);
        foreach (var name in payload.Keys.Where(ImageControls.Contains).ToArray()) payload.Remove(name);
        return payload;
    }

    private async Task<OpenAIImagesResponse> SendImagesAsync(string path, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var explicitUrl = payload.TryGetValue("response_format", out var format) && format.ValueKind == JsonValueKind.String && format.GetString() == "url";
        if (!payload.ContainsKey("response_format")) NativeMediaOptions.Set(payload, "response_format", "b64_json");

        using var client = CreateClient();
        var body = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, path, payload, ChatAuth(), headers, Json, ct);
        var fallback = payload.GetValueOrDefault("output_format") is { ValueKind: JsonValueKind.String } output ? output.GetString()! : "png";
        var result = CompatibleImageGeneration.ReadResult(body, Id, fallback, wrapProviderMetadata: true);
        if (!explicitUrl)
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    private static string NormalizeImage(string image)
    {
        if (Uri.TryCreate(image, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
            return image;
        if (image.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && image.Contains(";base64,", StringComparison.OrdinalIgnoreCase))
            return image;
        if (!System.Buffers.Text.Base64.IsValid(image, out var bytes) || bytes == 0)
            throw new ProviderRequestException("SenseNova requires an HTTP(S) URL or a base64 image.");
        if (bytes > 25 * 1024 * 1024) throw new ProviderRequestException("SenseNova input image exceeds the inline size limit.", 413);
        return $"data:image/png;base64,{image}";
    }
}
