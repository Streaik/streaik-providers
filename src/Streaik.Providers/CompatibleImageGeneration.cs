using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class CompatibleImageGeneration
{
    public static async Task<OpenAIImagesResponse> GenerateAsync(HttpClient client, string provider, string key,
        OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct,
        string path = "v1/images/generations")
    {
        var payload = ToObject(request);
        payload.Remove("stream");
        payload.Remove("partial_images");
        using var response = await SendAsync(client, HttpMethod.Post, path, JsonContent.Create(payload, options: Json),
            "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return ReadResult(body, provider, request.OutputFormat ?? "png");
    }

    internal static async Task<JsonElement> CompleteAsStreamAsync(HttpClient delivery, OpenAIImagesResponse result, bool edit, CancellationToken ct)
    {
#pragma warning disable CS0618 // Accept legacy upstream URLs; completed gateway events carry base64 only.
        if (result.Data is [{ B64Json: null or "", Url: { Length: > 0 } url } image])
#pragma warning restore CS0618
        {
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url,
                $"image/{(result.OutputFormat is "jpg" ? "jpeg" : result.OutputFormat ?? "png")}", 20 * 1024 * 1024, ct);
            image.B64Json = data;
            result.OutputFormat = mime[6..];
        }
        return NativeMediaOptions.CompletedImage(result, edit);
    }

    internal static OpenAIImagesResponse ReadResult(JsonElement body, string provider, string fallbackFormat)
    {
        var result = body.Deserialize<OpenAIImagesResponse>(Json) ?? throw new JsonException("Missing image response.");
        if (result.Data is not { Count: > 0 } || Array(Property(body, "data")).Any(image =>
            string.IsNullOrWhiteSpace(String(image, "b64_json")) && string.IsNullOrWhiteSpace(String(image, "url"))))
            throw new JsonException("The provider returned no usable images.");

        result.OutputFormat ??= fallbackFormat;
        if (Property(body, "created").ValueKind == JsonValueKind.Undefined)
            result.Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var metadata = (result.AdditionalProperties ??= new(StringComparer.Ordinal));
        // Keep native fields (including per-image diagnostics) without duplicating large image bodies.
        var raw = ToObject(body);
        foreach (var item in raw["data"]!.AsArray())
        {
            item!.AsObject().Remove("b64_json");
            item.AsObject().Remove("url");
        }
        metadata.TryAdd("providerMetadata", JsonSerializer.SerializeToElement(new Dictionary<string, object> { [provider] = raw }, Json));
        return result;
    }
}
