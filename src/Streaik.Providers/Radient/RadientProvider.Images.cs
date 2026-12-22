using System.Buffers.Text;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Radient;

internal sealed partial class RadientProvider : IImageProvider, IStreamingImagesProvider
{
    private const int ImageLimit = 32 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "n", "num_images", "size", "source_url", "image", "images", "files", "mask",
        "stream", "partial_images", "response_format", "request_id"
    };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(ImageBody(request.Prompt, request.N, request.Size, request.PartialImages, request.AdditionalProperties, null), request.Size, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("Radient does not support image masks.", 422);
        string source;
        if (request.Images is [{ ImageUrl: { Length: > 0 } url }] && request.ImageFiles is not { Length: > 0 })
            source = url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? ValidateImage(url, ImageLimit).DataUrl
                : PublicMediaDelivery.RequirePublicHttpsUri(url).AbsoluteUri;
        else if (request.ImageFiles is [{ } file] && request.Images is not { Length: > 0 })
        {
            if (file.Length is <= 0 or > ImageLimit) throw new ProviderRequestException("Invalid or oversized Radient image upload.", 422);
            using var buffer = new MemoryStream((int)file.Length);
            await file.CopyToAsync(buffer, ct);
            var upload = EmbeddedAttachment.Create(buffer.ToArray(), file.ContentType, file.FileName);
            if (!upload.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Radient image edits require an image upload.", 422);
            source = $"data:{upload.MediaType};base64,{Convert.ToBase64String(upload.Bytes)}";
        }
        else throw new ProviderRequestException("Radient image edits require exactly one image URL or upload.", 422);

        var body = ImageBody(request.Prompt, request.N, request.Size, request.PartialImages, request.AdditionalProperties, source);
        return await GenerateAsync(body, request.Size, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), edit: true, ct);

    private static Dictionary<string, JsonElement> ImageBody(string? prompt, int? count, string? size, int? partial,
        IReadOnlyDictionary<string, JsonElement>? options, string? source)
    {
        if (string.IsNullOrWhiteSpace(prompt) || count is <= 0) throw new ProviderRequestException("Radient requires an image prompt and a positive image count.");
        if (partial is > 0) throw new ProviderRequestException("Radient emits completed images only.", 422);
        var body = NativeMediaOptions.Read(Id, options, ImageControls, legacyMetadata: true);
        body.Remove("aspect_ratio", out var aspect);
        var nativeSize = (aspect.ValueKind == JsonValueKind.String ? aspect.GetString()?.Replace(':', '_') : null) switch
        {
            "1_1" => "square", "4_3" => "landscape_4_3", "3_4" => "portrait_4_3",
            "16_9" => "landscape_16_9", "9_16" => "portrait_16_9", _ => size == "1024x1024" ? "square_hd" : size
        };
        NativeMediaOptions.Set(body, "prompt", prompt);
        NativeMediaOptions.Set(body, "num_images", count ?? 1);
        body.TryAdd("sync_mode", JsonSerializer.SerializeToElement(false));
        if (nativeSize is not null) NativeMediaOptions.Set(body, "image_size", nativeSize);
        if (source is not null) NativeMediaOptions.Set(body, "source_url", source);
        return body;
    }

    private async Task<OpenAIImagesResponse> GenerateAsync(Dictionary<string, JsonElement> payload, string? size,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(80));
        var token = deadline.Token;
        try
        {
            var (body, _) = await NativeHttp.PostJsonAsync(client, "images/generate", payload, Bearer(key), headers, Json, token);
            var id = String(body, "request_id");
            while (true)
            {
                var status = String(body, "status")?.ToLowerInvariant();
                if (status is "failed" or "error" or "cancelled" or "canceled")
                    throw new ProviderRequestException("Radient image generation failed.", 502);
                if (status == "completed" || status is null && Property(body, "images").ValueKind == JsonValueKind.Array) break;
                id ??= String(body, "request_id");
                if (id is null || id.Length is 0 or > 256 || id.Any(char.IsControl))
                    throw new JsonException("Radient did not return a valid image request ID.");
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                body = await NativeHttp.GetAsync<JsonElement>(client, $"images/status?request_id={Uri.EscapeDataString(id)}", Bearer(key), token);
            }

            var urls = Array(Property(body, "images")).Select(image => String(image, "url")
                ?? throw new JsonException("Radient returned an image without a URL.")).ToArray();
            if (urls.Length == 0) throw new JsonException("Radient returned no images.");
            using var delivery = CreateClient(Assets);
            var remaining = ImageLimit;
            var result = new OpenAIImagesResponse { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Size = size, Data = [],
                AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(
                    NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(body, key, urls)), Json) } };
            foreach (var url in urls)
            {
                if (remaining <= 0) throw new ProviderRequestException("Radient image output is too large.", 413);
                if (url.Contains(key, StringComparison.Ordinal)) throw new JsonException("Radient returned an unsafe image URL.");
                var (data, mime) = url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    ? ParseOutputImage(url, remaining) : await PublicMediaDelivery.DownloadAsync(delivery, url, "image/png", remaining, token);
                if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || !Base64.IsValid(data, out var bytes) || bytes == 0)
                    throw new JsonException("Radient returned invalid image content.");
                remaining -= bytes;
                result.OutputFormat ??= mime[6..] == "jpg" ? "jpeg" : mime[6..];
                result.Data.Add(new() { B64Json = data });
            }
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("Radient image generation timed out.", 504);
        }
    }

    private static (string Data, string Mime) ParseOutputImage(string url, int limit)
    {
        try { var image = ValidateImage(url, limit); return (image.DataUrl[(image.DataUrl.IndexOf(',') + 1)..], image.Mime); }
        catch (ProviderRequestException ex) { throw new JsonException("Radient returned invalid inline image content.", ex); }
    }

    private static (string DataUrl, string Mime) ValidateImage(string url, int limit)
    {
        var separator = url.IndexOf(',');
        if (separator is < 18 or > 100 || !url.AsSpan(0, separator).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
            || !url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || !Base64.IsValid(url.AsSpan(separator + 1), out var bytes) || bytes == 0 || bytes > limit)
            throw new ProviderRequestException("Invalid or oversized Radient image data URL.", 422);
        return (url, url[5..(separator - 7)].ToLowerInvariant());
    }
}
