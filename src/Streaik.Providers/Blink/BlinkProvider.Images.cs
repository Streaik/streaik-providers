using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Blink;

internal sealed partial class BlinkProvider
{
    private const int ImageLimit = 24 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "prompt", "n", "images", "mask", "stream", "partial_images", "response_format" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request.Model, request.Prompt, request.N, request.OutputFormat, request.OutputCompression, request.AdditionalProperties, [], [], headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Mask is not null || request.MaskFile is not null) throw new ProviderRequestException("Blink image edits do not support masks.", 422);
        var urls = (request.Images ?? []).Select(image => image.ImageUrl
            ?? throw new ProviderRequestException("Blink image edits require an image or URL, not an OpenAI file ID.", 422)).ToArray();
        var files = request.ImageFiles ?? [];
        if (urls.Length + files.Length == 0) throw new ProviderRequestException("Blink image edits require an input image.");
        return ImagesAsync(request.Model, request.Prompt, request.N, request.OutputFormat, request.OutputCompression, request.AdditionalProperties, urls, files, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var frame in CompletedImages(result, edit: false)) yield return frame;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var frame in CompletedImages(result, edit: true)) yield return frame;
    }

    private static IEnumerable<JsonElement> CompletedImages(OpenAIImagesResponse result, bool edit)
    {
        foreach (var image in result.Data ?? [])
            yield return NativeMediaOptions.CompletedImage(new() { Data = [image], OutputFormat = result.OutputFormat,
                Usage = result.Usage, AdditionalProperties = result.AdditionalProperties }, edit);
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string model, string prompt, int? count, string? format, int? compression, Dictionary<string, JsonElement>? options,
        string[] references, Microsoft.AspNetCore.Http.IFormFile[] files, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt) || count is <= 0 or > 10 || references.Length + files.Length > 16)
            throw new ProviderRequestException("Blink images require a prompt, 1–10 outputs, and at most 16 reference images.");
        var key = ApiKey();
        var auth = NativeHttp.Bearer(key);
        using var client = CreateClient();
        var body = NativeMediaOptions.Read(Id, options, ImageControls);
        NativeMediaOptions.Set(body, "model", model);
        NativeMediaOptions.Set(body, "prompt", prompt);
        if (count is { } n) NativeMediaOptions.Set(body, "n", n);
        if (format is { Length: > 0 }) NativeMediaOptions.Set(body, "output_format", format);
        if (compression is { } level) NativeMediaOptions.Set(body, "output_compression", level);
        var urls = new List<string>();
        foreach (var reference in references)
        {
            if (reference.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                if (reference.Length > ImageLimit * 4 / 3 + 1024) throw new ProviderRequestException("Blink reference image is too large.", 413);
                var inline = EmbeddedAttachment.FromDataUrl(reference, null);
                urls.Add(await UploadAsync(Convert.ToBase64String(inline.Bytes), inline.MediaType));
            }
            else if (Uri.TryCreate(reference, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
                urls.Add(reference); // Blink resolves the reference; the gateway does not fetch client URLs.
            else throw new ProviderRequestException("Invalid Blink reference image.");
        }
        foreach (var file in files)
        {
            if (!file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("Expected an image upload.", 415);
            await using var stream = file.OpenReadStream();
            urls.Add(await UploadAsync(await BoundedBase64Async(stream, ImageLimit, ct), file.ContentType));
        }
        if (urls.Count != 0) NativeMediaOptions.Set(body, "images", urls);

        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "image", body, auth, headers, Json, ct);
        var native = Property(raw, "result");
        using var assets = CreateClient(Assets);
        var output = new List<OpenAIImageData>();
        var deliveredFormat = format ?? ScalarText(body.GetValueOrDefault("output_format"));
        var urlsToRedact = new List<string>();
        foreach (var row in Array(Property(native, "data")).Take(10))
        {
            if (String(row, "url") is not { Length: > 0 } url) continue;
            urlsToRedact.Add(url);
            var asset = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var fallback = asset.AbsolutePath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "image/webp"
                : asset.AbsolutePath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || asset.AbsolutePath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : "image/png";
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, fallback, ImageLimit, ct);
            deliveredFormat ??= mime.Split('/')[1];
            output.Add(new() { B64Json = data });
        }
        if (output.Count == 0) throw new JsonException("Blink did not return an image.");
        var safe = NativeMediaOptions.SafeResult(raw, key);
        foreach (var url in urlsToRedact) safe = NativeMediaOptions.SafeResult(safe, key, url);
        var usage = Property(raw, "usage");
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = output, OutputFormat = deliveredFormat,
            Usage = usage.ValueKind == JsonValueKind.Object ? usage.Deserialize<OpenAIImageUsage>(Json) : null,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, safe), Json) } };

        async Task<string> UploadAsync(string data, string mime)
        {
            var uploaded = await NativeHttp.PostAsync<object, JsonElement>(client, "../upload", new { data, mime_type = mime }, auth, headers, Json, ct);
            return PublicMediaDelivery.RequirePublicHttpsUri(String(uploaded, "url")).AbsoluteUri;
        }
    }

    private static string? ScalarText(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
