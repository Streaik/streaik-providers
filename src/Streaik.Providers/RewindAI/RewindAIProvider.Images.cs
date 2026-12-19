using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.RewindAI;

internal sealed partial class RewindAIProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "partial_images", "response_format", "images", "files", "mask" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, headers, request.ResponseFormat == "url" && request.Stream != true, ct);

    private async Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        bool explicitUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("An image prompt is required.");
        var body = Options(request.AdditionalProperties, ImageControls);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "prompt", request.Prompt);
        SetIfPresent(body, "size", request.Size);
        SetIfPresent(body, "n", request.N);
        SetIfPresent(body, "output_format", request.OutputFormat);
        SetIfPresent(body, "response_format", explicitUrl ? "url" : request.ResponseFormat == "b64_json" ? "b64_json" : null);
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "images/generations", body, Bearer(key), headers, Json, ct);
        var format = ImageMime(Text(raw, "output_format", "format")
            ?? (body.GetValueOrDefault("output_format") is { ValueKind: JsonValueKind.String } nativeFormat ? nativeFormat.GetString() : null));
        var outputs = Property(raw, "data") is { ValueKind: JsonValueKind.Array } data ? Array(data)
            : Property(raw, "images") is { ValueKind: JsonValueKind.Array } images ? Array(images) : [raw];
        var values = outputs.Select(item => (Value: item.ValueKind == JsonValueKind.String ? item.GetString() : Text(item, "url", "b64_json", "image", "data"),
            Format: Text(item, "output_format", "format"))).Where(item => !string.IsNullOrWhiteSpace(item.Value))
            .DistinctBy(item => item.Value, StringComparer.Ordinal).ToArray();
        var result = new OpenAIImagesResponse { Created = ProviderModelJson.ReadCreated(raw) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        using var delivery = CreateClient(Assets);
        const int inlineLimit = 20 * 1024 * 1024;
        var remaining = inlineLimit;
        List<OpenAIImageData> mapped = [];
        foreach (var (value, outputFormat) in values)
        {
            var mime = outputFormat is null ? format : ImageMime(outputFormat);
            if (IsWebUrl(value!))
            {
                if (explicitUrl)
                {
                    _ = PublicMediaDelivery.RequirePublicHttpsUri(value!);
#pragma warning disable CS0618 // The existing image contract allows an explicit URL response.
                    mapped.Add(new() { Url = value });
#pragma warning restore CS0618
                }
                else
                {
                    (var encoded, mime) = await PublicMediaDelivery.DownloadAsync(delivery, value!, mime, remaining, ct);
                    AddInline(encoded);
                }
            }
            else if (InlineData(value!, "image", ref mime) is { } encoded) AddInline(encoded);
            void AddInline(string encoded)
            {
                if (!Base64.IsValid(encoded, out var size) || size == 0) throw new JsonException("RewindAI returned invalid image data.");
                if ((remaining -= size) < 0) throw new ProviderRequestException("Image output exceeds the gateway's inline size limit.", 413);
                mapped.Add(new() { B64Json = encoded });
                result.OutputFormat ??= mime[6..];
            }
        }
        if (mapped.Count == 0) throw new JsonException("RewindAI returned no usable images.");
        result.Data = mapped;
        result.OutputFormat ??= format[6..];
        result.AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(
            NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(raw, key, values.Select(value => value.Value!))), Json) };
        return result;
    }

    private static string ImageMime(string? format) => format?.ToLowerInvariant() switch
    {
        "jpg" or "jpeg" or "image/jpeg" => "image/jpeg",
        "webp" or "image/webp" => "image/webp",
        "gif" or "image/gif" => "image/gif",
        _ => "image/png"
    };

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateAsync(request, headers, explicitUrl: false, ct);
        foreach (var image in result.Data!)
            yield return NativeMediaOptions.CompletedImage(result, false, image.B64Json!);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("RewindAI does not expose an image editing endpoint.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("RewindAI does not expose an image editing endpoint.", 422);
}
