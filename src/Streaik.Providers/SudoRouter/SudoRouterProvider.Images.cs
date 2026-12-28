using System.Buffers.Text;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class SudoRouterProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, request.ResponseFormat == "url" && request.Stream != true, headers, ct);

    private Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, bool urls, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImageFields(request);
        Set(fields, "response_format", urls ? "url" : "b64_json");
        return ReadImagesAsync("images/generations", JsonContent.Create(fields, options: Json), request.OutputFormat, urls, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImageFields(request);
        const string endpoint = "images/edits";
        if (request.ImageFiles is not { Length: > 0 } && request.MaskFile is null)
            return await ReadImagesAsync(endpoint, JsonContent.Create(fields, options: Json), request.OutputFormat, false, headers, ct);

        if (request.MaskFile is not null) RemoveFields(fields, "mask");
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image[]", file);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        return await ReadImagesAsync(endpoint, form, request.OutputFormat, false, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateAsync(request, false, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static Dictionary<string, JsonElement> ImageFields<T>(T request)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: new HashSet<string>(StringComparer.Ordinal) { "output_format" });
        RemoveFields(fields, "stream", "partial_images");
        return fields;
    }

    private async Task<OpenAIImagesResponse> ReadImagesAsync(string endpoint, HttpContent content, string? format, bool urls,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var owned = content;
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, endpoint, content, "Bearer", key, headers, ct);
        await response.Content.LoadIntoBufferAsync((ImageLimit + 2L) / 3 * 4 + 1024 * 1024, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var result = CompatibleImageGeneration.ReadResult(raw, Id, format ?? "png", wrapProviderMetadata: true);
        using var delivery = CreateClient(Assets);
        var remaining = ImageLimit;
        foreach (var image in result.Data!)
        {
#pragma warning disable CS0618 // The URL format is returned only when explicitly requested.
            if (urls && image.Url is { Length: > 0 } url)
            {
                image.Url = PublicMediaDelivery.RequirePublicHttpsUri(url).AbsoluteUri;
                continue;
            }
            if (string.IsNullOrWhiteSpace(image.B64Json) && image.Url is { Length: > 0 } download)
            {
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, download,
                    result.OutputFormat is "jpg" or "jpeg" ? "image/jpeg" : $"image/{result.OutputFormat}", remaining, ct);
                image.B64Json = data;
                result.OutputFormat = mime[6..];
            }
            image.Url = null;
#pragma warning restore CS0618
            var encoded = StripDataUrl(image.B64Json ?? "");
            if (!Base64.IsValid(encoded, out var length) || length <= 0) throw new JsonException("SudoRouter returned invalid inline image data.");
            if (length > remaining) throw new ProviderRequestException("Image output exceeds the gateway's inline size limit.", 413);
            image.B64Json = encoded;
            remaining -= length;
        }
        return result;
    }

    private static string StripDataUrl(string value)
        => value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && value.IndexOf(',') is > 0 and var comma
            && value[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) ? value[(comma + 1)..] : value;
}
