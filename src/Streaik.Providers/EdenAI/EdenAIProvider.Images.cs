using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EdenAI;

internal sealed partial class EdenAIProvider : IImageModelRoutingProvider, IStreamingImagesProvider
{
    private const int ImageLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "n", "size", "images", "image", "mask", "stream", "partial_images"
    };

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => model != SmartRoutingModel && (await ModelsAsync("images/models", ApiKey(), ct)).Any(item => String(item, "id") == model);

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync("images/generations", ImageBody(request.AdditionalProperties, request.Model, request.Prompt, request.N, request.Size, request.OutputFormat), headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ImageBody(request.AdditionalProperties, request.Model, request.Prompt, request.N, request.Size, request.OutputFormat);
        var count = (request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0);
        if (count is < 1 or > 16) throw new ProviderRequestException("EdenAI edits require one to sixteen images.");
        if (request.MaskFile is not null && request.Mask is not null) throw new ProviderRequestException("Provide only one mask.");
        var images = new List<OpenAIImageReference>(count);
        foreach (var image in request.Images ?? []) images.Add(Reference(image));
        foreach (var file in request.ImageFiles ?? []) images.Add(new() { ImageUrl = await CompatibleImageGeneration.DataImageAsync(file, ct) });
        NativeMediaOptions.Set(body, "images", images);
        if (request.Mask is not null) NativeMediaOptions.Set(body, "mask", Reference(request.Mask));
        if (request.MaskFile is { } mask) NativeMediaOptions.Set(body, "mask", new OpenAIImageReference { ImageUrl = await CompatibleImageGeneration.DataImageAsync(mask, ct) });
        return await ImageAsync("images/edits", body, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static Dictionary<string, JsonElement> ImageBody(Dictionary<string, JsonElement>? options, string model,
        string prompt, int? count, string? size, string? format)
    {
        if (count is < 1 or > 16) throw new ProviderRequestException("EdenAI requires between one and sixteen outputs.");
        var body = NativeMediaOptions.Read(Id, options, ImageControls);
        NativeMediaOptions.Set(body, "model", model);
        NativeMediaOptions.Set(body, "prompt", RequireText(prompt, "a prompt"));
        if (count is { } n) NativeMediaOptions.Set(body, "n", n);
        if (size is { Length: > 0 }) NativeMediaOptions.Set(body, "size", size);
        if (format is { Length: > 0 }) NativeMediaOptions.Set(body, "output_format", format);
        return body;
    }

    private static OpenAIImageReference Reference(OpenAIImageReference? reference)
    {
        if (reference is { FileId.Length: > 0, ImageUrl: null }) return reference;
        if (reference is { FileId: null, ImageUrl: { Length: > 0 } url }
            && (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                || Uri.TryCreate(url, UriKind.Absolute, out var remote) && remote.Scheme is "http" or "https" && remote.UserInfo.Length == 0)) return reference;
        throw new ProviderRequestException("EdenAI requires exactly one file ID or image URL per reference.");
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string path, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, path, JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
        if (Property(raw, "data") is not { ValueKind: JsonValueKind.Array } data || data.GetArrayLength() is < 1 or > 16)
            throw new JsonException("EdenAI did not return a valid image batch.");

        var normalized = ToObject(raw);
        var native = ToObject(raw);
        var fallback = String(raw, "output_format") ?? Format(payload.GetValueOrDefault("output_format")) ?? "png";
        string? batchFormat = null;
        using var delivery = CreateClient(Assets);
        for (var i = 0; i < data.GetArrayLength(); i++)
        {
            if (normalized["data"]![i] is not JsonObject item || native["data"]![i] is not JsonObject metadata)
                throw new JsonException("Invalid EdenAI image result.");
            var upstream = data[i];
            var url = String(upstream, "url");
            var base64 = String(upstream, "b64_json");
            var format = fallback;
            if (string.IsNullOrWhiteSpace(base64) && url?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) == true)
            {
                var comma = url.IndexOf(',');
                if (comma is < 12 or > 64 || !url[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw new JsonException("Invalid EdenAI image data URL.");
                (base64, format) = (url[(comma + 1)..], url[11..(comma - 7)]);
            }
            else if (string.IsNullOrWhiteSpace(base64) && url is not null)
            {
                // Dedicated public-asset transport does not inherit the API key or request headers.
                var asset = await PublicMediaDelivery.DownloadAsync(delivery, url, $"image/{(fallback == "jpg" ? "jpeg" : fallback)}", ImageLimit, ct);
                (base64, format) = (asset.Data, asset.Mime[6..]);
            }
            if (base64 is not { Length: > 0 } || base64.Length > ((ImageLimit + 2) / 3) * 4
                || !System.Buffers.Text.Base64.IsValid(base64, out var bytes) || bytes is <= 0 or > ImageLimit)
                throw new JsonException("EdenAI did not return a valid inline image.");
            format = format == "jpg" ? "jpeg" : format;
            if (batchFormat is not null && format != batchFormat) throw new JsonException("EdenAI returned mixed image formats.");
            batchFormat = format;
            metadata.Remove("b64_json"); metadata.Remove("url");
            item.Remove("url"); item["b64_json"] = base64;
        }
        normalized["output_format"] = batchFormat;
        var result = CompatibleImageGeneration.ReadInlineResult(JsonSerializer.SerializeToElement(normalized), Id, fallback, native);
        var safe = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(native), key);
        result.AdditionalProperties!["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(safe, ReportedProviderCost.Amount(Property(raw, "cost"))), Json);
        return result;

        static string? Format(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
