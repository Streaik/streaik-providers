using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class FreedomGPTProvider
{
    private const int ImageLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "n", "stream", "response_format", "partial_images", "images", "files", "mask"
    };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var payload = Read(Id, request.AdditionalProperties, ImageControls);
        Set(payload, "model", request.Model);
        Set(payload, "prompt", request.Prompt);
        if (request.N is { } count)
        {
            if (count <= 0) throw new ProviderRequestException("FreedomGPT requires a positive image count.");
            Set(payload, "numberOfImages", count);
        }
        else if (payload.Keys.FirstOrDefault(name => name.Equals("numberOfImages", StringComparison.OrdinalIgnoreCase)) is { } field)
        {
            if (payload[field] is not { ValueKind: JsonValueKind.Number } supplied || !supplied.TryGetInt32(out var n) || n <= 0)
                throw new ProviderRequestException("FreedomGPT numberOfImages must be a positive integer.");
            Set(payload, "numberOfImages", n);
        }

        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "images/generations", payload, Bearer(key), headers, Json, ct);
        if (Property(raw, "data") is not { ValueKind: JsonValueKind.Array } items || items.GetArrayLength() is < 1 or > 16)
            throw new JsonException("FreedomGPT returned an invalid image batch.");

        using var delivery = CreateClient(Assets);
        var urls = new List<string>();
        var images = new List<OpenAIImageData>();
        var remaining = ImageLimit;
        string? format = null;
        foreach (var item in items.EnumerateArray())
        {
            var url = String(item, "url") ?? throw new JsonException("FreedomGPT returned an image without a URL.");
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                _ => "image/png"
            };
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, remaining, ct);
            if (data.Length == 0) throw new JsonException("FreedomGPT returned an empty image.");
            remaining -= System.Buffers.Text.Base64.IsValid(data, out var length) ? length : throw new JsonException("Invalid image data.");
            var nextFormat = mime[(mime.IndexOf('/') + 1)..];
            if (format is not null && format != nextFormat) throw new JsonException("FreedomGPT returned mixed image formats.");
            format = nextFormat;
            urls.Add(url);
            images.Add(new() { B64Json = data, RevisedPrompt = String(item, "revised_prompt") });
        }
        return new()
        {
            Created = ProviderModelJson.ReadCreated(raw) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = format, Data = images,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(Id, SafeMediaResult(raw, key, urls)), Json) }
        };
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data!)
        {
            ct.ThrowIfCancellationRequested();
            yield return CompletedImage(result, edit: false, image.B64Json!);
        }
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("FreedomGPT does not support image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("FreedomGPT does not support image editing.", 422);
}
