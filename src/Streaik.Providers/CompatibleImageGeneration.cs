using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class CompatibleImageGeneration
{
    internal static async Task<string> DataImageAsync(IFormFile file, CancellationToken ct)
    {
        using var input = file.OpenReadStream();
        var mime = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(file.ContentType, out var type)
            && type.MediaType is { } mediaType && mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? mediaType : "image/png";
        return $"data:{mime};base64,{await BoundedBase64Async(input, 25 * 1024 * 1024, ct)}";
    }

    internal static async IAsyncEnumerable<JsonElement> CompleteBatchAsync(Task<OpenAIImagesResponse> pending, bool edit,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await pending;
        foreach (var image in result.Data ?? [])
        {
            ct.ThrowIfCancellationRequested();
            yield return NativeMediaOptions.CompletedImage(new()
            {
                Data = [image], Created = result.Created, Background = result.Background, OutputFormat = result.OutputFormat,
                Quality = result.Quality, Size = result.Size, Usage = result.Usage, AdditionalProperties = result.AdditionalProperties
            }, edit);
        }
    }

    internal static OpenAIImagesResponse ReadInlineResult(JsonElement body, string provider, string fallbackFormat, JsonObject? native = null)
    {
        var result = body.Deserialize<OpenAIImagesResponse>(Json) ?? throw new JsonException("Missing image response.");
        result.Data = (result.Data ?? []).Where(item => !string.IsNullOrWhiteSpace(item?.B64Json)).ToList();
        if (result.Data.Count == 0) throw new JsonException("The provider returned no inline images.");
#pragma warning disable CS0618 // Never expose provider URLs from these inline adapters.
        foreach (var image in result.Data) image.Url = null;
#pragma warning restore CS0618
        result.OutputFormat ??= fallbackFormat;
        if (Property(body, "created").ValueKind == JsonValueKind.Undefined)
            result.Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (native is null)
        {
            native = ToObject(body);
            foreach (var item in native["data"]!.AsArray().OfType<JsonObject>())
            {
                item.Remove("b64_json");
                item.Remove("url");
            }
        }
        (result.AdditionalProperties ??= [])["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(provider, native), Json);
        if (Property(body, "usage") is { ValueKind: JsonValueKind.Object } usage && result.Usage is { } mapped)
        {
            if (mapped.InputTokens is null && Property(usage, "prompt_tokens") is { ValueKind: JsonValueKind.Number } input && input.TryGetInt32(out var inputs))
                mapped.InputTokens = inputs;
            if (mapped.OutputTokens is null && Property(usage, "completion_tokens") is { ValueKind: JsonValueKind.Number } output && output.TryGetInt32(out var outputs))
                mapped.OutputTokens = outputs;
        }
        return result;
    }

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

    private static readonly HashSet<string> ImageOptionOverrides = new(StringComparer.Ordinal) { "output_format" };

    internal static async Task<OpenAIImagesResponse> GenerateInlineByDefaultAsync(HttpClient client, HttpClient delivery, string provider, string key,
        OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct, string fallbackFormat = "png",
        IReadOnlySet<string>? scopedOverrides = null, string path = "images/generations", bool requestDefaultFormat = true,
        Func<JsonElement, string?>? errorCode = null, bool omitModel = false)
    {
        var payload = NativeOptionsPayload.Build(request, provider, Json, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: scopedOverrides ?? ImageOptionOverrides);
        if (omitModel) payload.Remove("model");
        foreach (var field in payload.Keys.Where(name => name.Equals("partial_images", StringComparison.OrdinalIgnoreCase)
            || name.Equals("stream", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(field);
        var explicitUrl = request.ResponseFormat == "url" && request.Stream != true;
        if (requestDefaultFormat || request.ResponseFormat is not null)
            NativeMediaOptions.Set(payload, "response_format", explicitUrl ? "url" : "b64_json");
        using var response = await SendAsync(client, HttpMethod.Post, path, JsonContent.Create(payload, options: Json),
            "Bearer", key, headers, ct, errorCode);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var format = payload.GetValueOrDefault("output_format") is { ValueKind: JsonValueKind.String } output ? output.GetString() : null;
        var result = ReadResult(body, provider, format ?? fallbackFormat, wrapProviderMetadata: true);
        if (!explicitUrl) await InlineImagesAsync(delivery, result, ct);
        return result;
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

    internal static async Task InlineImagesAsync(HttpClient delivery, OpenAIImagesResponse result, CancellationToken ct)
    {
        const int limit = 20 * 1024 * 1024;
        var remaining = limit;
        foreach (var image in result.Data ?? [])
        {
#pragma warning disable CS0618 // URL results are downloaded only for protocols that require inline data.
            if (string.IsNullOrWhiteSpace(image.B64Json) && image.Url is { } url)
            {
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url,
                    result.OutputFormat is "jpeg" or "jpg" ? "image/jpeg" : "image/png", remaining, ct);
                if (data.Length == 0) throw new IOException("The provider returned an empty image.");
                image.B64Json = data;
                result.OutputFormat = mime[6..];
            }
            image.Url = null;
#pragma warning restore CS0618
            if (image.B64Json is { } encoded)
                remaining -= encoded.Length / 4 * 3 - (encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0);
            if (remaining < 0) throw new ProviderRequestException("Image output exceeds the gateway's inline size limit.", 413);
        }
    }

    internal static OpenAIImagesResponse ReadResult(JsonElement body, string provider, string fallbackFormat, bool wrapProviderMetadata = false)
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
        var providerMetadata = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(provider, raw), Json);
        if (wrapProviderMetadata) metadata["providerMetadata"] = providerMetadata;
        else metadata.TryAdd("providerMetadata", providerMetadata);
        return result;
    }
}
