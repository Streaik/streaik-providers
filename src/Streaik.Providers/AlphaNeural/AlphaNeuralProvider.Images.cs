using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AlphaNeuralProvider
{
    private const int ImageLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "input", "messages", "n", "size", "stream", "partial_images",
        "image", "images", "files", "mask", "seed", "aspect_ratio", "aspectRatio"
    };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        var format = request.ResponseFormat ?? Format("response_format") ?? Format("responseFormat");
        foreach (var key in fields.Keys.Where(key => key.Equals("response_format", StringComparison.OrdinalIgnoreCase)
            || key.Equals("responseFormat", StringComparison.OrdinalIgnoreCase)).ToArray()) fields.Remove(key);
        var gptImage = request.Model.Split('/')[^1].StartsWith("gpt-image-", StringComparison.OrdinalIgnoreCase);
        if (!gptImage && format is not null) fields["response_format"] = JsonSerializer.SerializeToElement(format);
        var standard = JsonSerializer.SerializeToElement(request, Json);
        foreach (var property in standard.EnumerateObject())
        {
            // Transport, routing and input come only from the typed request.
            if (property.Name is "model" or "prompt" or "n" or "size" or "quality" or "style" or "user" or "background"
                or "output_format" or "output_compression" or "moderation" or "safety_identifier")
                fields[property.Name] = property.Value;
        }
        fields["stream"] = JsonSerializer.SerializeToElement(false);
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, CompatiblePath("images/generations"), fields, Bearer(ApiKey()), headers, Json, ct);
        var result = body.Deserialize<OpenAIImagesResponse>(Json) ?? throw new JsonException("Missing AlphaNeural image response.");
        if (result.Data is not { Count: > 0 } data) throw new JsonException("AlphaNeural returned no images.");
        var raw = ToObject(body);
        foreach (var (item, index) in data.Select((item, index) => (item, index)))
        {
            var native = Property(body, "data")[index];
            if (native.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid AlphaNeural image item.");
            item.B64Json ??= String(native, "base64") ?? String(native, "data");
            if (raw["data"]![index] is { } node)
                foreach (var binary in new[] { "b64_json", "base64", "data" })
                    if (String(native, binary) is not null) node.AsObject().Remove(binary);
        }
        var extras = result.AdditionalProperties ??= new();
        extras["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, raw), Json);
        result.Size ??= request.Size;
        result.Quality ??= request.Quality;
        result.Background ??= request.Background;
        result.OutputFormat ??= request.OutputFormat ?? ImageFormat(Property(body, "data")[0]);
        if (request.Stream == true || format == "b64_json" || gptImage)
        {
            using var delivery = CreateClient(Assets);
            await InlineImagesAsync(delivery, result, ct);
        }
        return result;

        string? Format(string field) => fields.GetValueOrDefault(field) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        request.Stream = true;
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data!)
        {
            ct.ThrowIfCancellationRequested();
            var single = new OpenAIImagesResponse { Created = result.Created, Data = [image], Usage = result.Usage,
                OutputFormat = result.OutputFormat, Size = result.Size, Background = result.Background, Quality = result.Quality,
                AdditionalProperties = result.AdditionalProperties };
            yield return NativeMediaOptions.CompletedImage(single, edit: false);
        }
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("AlphaNeural supports text-to-image generation only.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("AlphaNeural supports text-to-image generation only.", 422);

    internal static async Task InlineImagesAsync(HttpClient delivery, OpenAIImagesResponse result, CancellationToken ct)
    {
        foreach (var image in result.Data ?? [])
        {
            if (!string.IsNullOrWhiteSpace(image.B64Json)) continue;
#pragma warning disable CS0618 // Normalize compatibility URLs for protocols that require inline images.
            if (image.Url is not { Length: > 0 } url) throw new JsonException("AlphaNeural returned an image without data or a URL.");
            var fallback = result.OutputFormat is { Length: > 0 } format ? $"image/{(format == "jpg" ? "jpeg" : format)}" : "image/png";
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, ImageLimit, ct);
            if (data.Length == 0 || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new IOException("AlphaNeural returned a non-image asset.");
            image.B64Json = data;
            image.Url = null;
#pragma warning restore CS0618
            result.OutputFormat ??= mime[6..];
        }
        result.OutputFormat ??= "png";
    }

    private static string? ImageFormat(JsonElement item)
    {
        var declared = String(item, "mime_type") ?? String(item, "mimeType") ?? String(item, "content_type") ?? String(item, "format");
        if (declared?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true) return declared[6..].ToLowerInvariant();
        if (declared is "png" or "jpg" or "jpeg" or "webp" or "gif") return declared;
        if (!Uri.TryCreate(String(item, "url"), UriKind.Absolute, out var url)) return null;
        var extension = Path.GetExtension(url.AbsolutePath).ToLowerInvariant();
        return extension is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" ? extension[1..] : null;
    }
}
