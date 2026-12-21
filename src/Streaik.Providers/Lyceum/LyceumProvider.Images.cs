using System.Buffers.Text;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Lyceum;

internal sealed partial class LyceumProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "prompt", "stream", "partial_images", "response_format", "output_format", "size", "n" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, false, false, headers, ct);

    // This compatibility route deliberately uses the same generation endpoint, which ignores the source files.
    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties,
            request.Images?.Length > 0 || request.ImageFiles?.Length > 0, request.Mask is not null || request.MaskFile is not null, headers, ct);

    private async Task<OpenAIImagesResponse> GenerateImageAsync(string model, string prompt, string? size, int? count,
        IReadOnlyDictionary<string, JsonElement>? options, bool hasFiles, bool hasMask, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Lyceum requires an image model and prompt.");
        var fields = NativeMediaOptions.Read(Id, options, ImageControls, legacyMetadata: true);
        var warnings = new List<object>();
        if (size is not null) warnings.Add(Unsupported("size"));
        if (count is not null) warnings.Add(Unsupported("n"));
        if (fields.Remove("seed")) warnings.Add(Unsupported("seed"));
        if (hasFiles) warnings.Add(Unsupported("files"));
        if (hasMask) warnings.Add(Unsupported("mask"));
        fields.Remove("aspectRatio", out var aspect);
        if (!fields.ContainsKey("aspect_ratio"))
        {
            NativeMediaOptions.Set(fields, "aspect_ratio", aspect.ValueKind == JsonValueKind.String ? aspect.GetString()! : "1:1");
        }
        NativeMediaOptions.Set(fields, "model", model);
        NativeMediaOptions.Set(fields, "prompt", prompt);

        var key = ApiKey();
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "images/generations", fields, Bearer(key), headers, Json, ct);
        var url = String(raw, "image_url") ?? throw new JsonException("Lyceum returned no image.");
        string encoded, mime;
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = url.IndexOf(',');
            if (comma is < 12 or > 96 || !url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new JsonException("Lyceum returned an invalid image data URL.");
            encoded = url[(comma + 1)..];
            mime = url[5..(comma - 7)];
        }
        else
        {
            var asset = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var fallback = Path.GetExtension(asset.AbsolutePath).ToLowerInvariant() switch
            { ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/png" };
            if (asset.IdnHost.Equals(client.BaseAddress?.IdnHost, StringComparison.OrdinalIgnoreCase))
            {
                // Lyceum can serve protected images from its API. Never attach credentials to a separate asset host.
                using var request = new HttpRequestMessage(HttpMethod.Get, asset);
                Bearer(key)(request.Headers);
                using var reply = await NativeHttp.SendAsync(client, request, ct);
                if (reply.Content.Headers.ContentLength > ImageLimit) throw new ProviderRequestException("Lyceum image exceeds the inline size limit.", 413);
                mime = reply.Content.Headers.ContentType?.MediaType is null or "application/octet-stream"
                    ? fallback : reply.Content.Headers.ContentType.MediaType.ToLowerInvariant();
                await using var stream = await reply.Content.ReadAsStreamAsync(ct);
                encoded = await BoundedBase64Async(stream, ImageLimit, ct);
            }
            else
            {
                using var delivery = CreateClient(Assets);
                (encoded, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, ImageLimit, ct);
            }
        }
        if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || !Base64.IsValid(encoded.AsSpan(), out var bytes) || bytes is <= 0 or > ImageLimit)
            throw new JsonException("Lyceum returned invalid or oversized image data.");
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = mime[6..], Data = [new() { B64Json = encoded }],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id,
                NativeMediaOptions.SafeMediaResult(raw, key, [url])), Json), ["warnings"] = JsonSerializer.SerializeToElement(warnings, Json) } };
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static object Unsupported(string feature) => new { type = "unsupported", feature };
}
