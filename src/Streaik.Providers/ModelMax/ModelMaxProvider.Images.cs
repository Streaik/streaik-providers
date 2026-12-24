using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ModelMax;

internal sealed partial class ModelMaxProvider
{
    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("ModelMax image generation requires a prompt.");
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        payload.Remove("stream");
        foreach (var field in payload.Keys.Where(name => name.Equals("partial_images", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(field);
        // The native endpoint returns a completed batch. Preserve its default format unless explicitly selected.
        var returnUrl = request.ResponseFormat == "url" && request.Stream != true;
        if (request.ResponseFormat is not null)
            NativeMediaOptions.Set(payload, "response_format", returnUrl ? "url" : "b64_json");

        var key = ApiKey();
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "images/generations", payload, Bearer(key), headers, Json, ct);
        var items = Array(Property(raw, "data")).Select(item => (Url: String(item, "url"), Data: String(item, "b64_json"))).ToArray();
        var assets = items.SelectMany(item => new[] { item.Url, item.Data }).OfType<string>();
        var fallback = request.OutputFormat ?? "png";
        // Keep real asset values only in the actual result, not in duplicated provider metadata.
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeMediaResult(raw, key, assets), Id, fallback, wrapProviderMetadata: true);

        if (Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage)
        {
            result.Usage ??= new();
            result.Usage.InputTokens ??= Tokens(usage, "prompt_tokens");
            result.Usage.OutputTokens ??= Tokens(usage, "completion_tokens");
        }

        using var delivery = CreateClient(Assets);
        var remaining = 20 * 1024 * 1024;
        foreach (var (image, asset) in result.Data!.Zip(items))
        {
            ct.ThrowIfCancellationRequested();
            image.B64Json = SafeAsset(asset.Data);
#pragma warning disable CS0618 // ModelMax can return legacy URLs in its native image envelope.
            image.Url = SafeAsset(asset.Url);
            if (image.B64Json is not { Length: > 0 } && image.Url is { Length: > 0 } url)
            {
                if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                {
                    var comma = url.IndexOf(',');
                    if (comma is < 18 or > 64 || !url[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                        throw new JsonException("Invalid ModelMax image data URL.");
                    image.B64Json = url[(comma + 1)..];
                    result.OutputFormat = url[11..(comma - 7)].ToLowerInvariant();
                }
                else if (returnUrl)
                {
                    PublicMediaDelivery.RequirePublicHttpsUri(url);
                    continue;
                }
                else
                {
                    var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, $"image/{result.OutputFormat}", remaining, ct);
                    image.B64Json = data;
                    result.OutputFormat = mime[6..];
                }
            }
            image.Url = null;
#pragma warning restore CS0618
            remaining -= ImageBytes(image.B64Json, remaining);
        }
        return result;

        string? SafeAsset(string? asset) => asset == key || key.Length >= 8 && asset?.Contains(key, StringComparison.Ordinal) == true ? null : asset;
    }

    private static int? Tokens(JsonElement usage, string name)
        => Property(usage, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var count) ? count : null;

    private static int ImageBytes(string? data, int remaining)
    {
        if (data is null || !System.Buffers.Text.Base64.IsValid(data, out var length) || length == 0)
            throw new JsonException("ModelMax returned invalid image data.");
        if (length > remaining) throw new ProviderRequestException("Image output exceeds the gateway's inline size limit.", 413);
        return length;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("ModelMax supports image generation, not image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("ModelMax supports image generation, not image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);
}
