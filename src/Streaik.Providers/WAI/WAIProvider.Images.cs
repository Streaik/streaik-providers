using System.Buffers.Text;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class WAIProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> UploadFields = new(StringComparer.OrdinalIgnoreCase)
        { "image", "image[]", "images", "image_url", "mask", "mask[]", "mask_url" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = GenerationFields(request, false);
        return ReadImagesAsync("images/generations", JsonContent.Create(fields, options: Json), request.OutputFormat, KeepsUrls(fields), headers, ct);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImageFields(request, false, request.Size, request.Quality);
        return ReadImagesAsync("images/edits", EditContent(request, fields), request.OutputFormat, KeepsUrls(fields), headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamImagesCoreAsync("images/generations", JsonContent.Create(GenerationFields(request, true), options: Json), "image_generation.completed", headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamImagesCoreAsync("images/edits", EditContent(request, ImageFields(request, true, request.Size, request.Quality)), "image_edit.completed", headers, ct);

    private static Dictionary<string, JsonElement> GenerationFields(OpenAIImageGenerationRequest request, bool stream)
        => ImageFields(request, stream, request.Size, request.Quality, request.ResponseFormat is null);

    private static Dictionary<string, JsonElement> ImageFields<T>(T request, bool stream, string? size, string? quality, bool allowScopedFormat = false)
    {
        var scoped = new HashSet<string>(StringComparer.Ordinal);
        if (size is null) scoped.Add("size");
        if (quality is null) scoped.Add("quality");
        if (allowScopedFormat) scoped.Add("response_format");
        var fields = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true, scopedOverrides: scoped);
        foreach (var name in fields.Keys.Where(UploadFields.Contains).ToArray()) fields.Remove(name);
        if (!stream) fields.Remove("partial_images");
        return fields;
    }

    private static bool KeepsUrls(Dictionary<string, JsonElement> fields)
        => fields.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } format && format.ValueEquals("url");

    private static MultipartFormDataContent EditContent(OpenAIImageEditRequest request, Dictionary<string, JsonElement> fields)
    {
        if (request.ImageFiles is not { Length: > 0 } && request.Images is not { Length: > 0 })
            throw new ProviderRequestException("WAI image edits require an uploaded or inline image.");
        var form = new MultipartFormDataContent();
        try
        {
            foreach (var (name, value) in fields)
            {
                if (name.Length == 0 || name.Any(ch => char.IsControl(ch) || ch is '"' or '\\'))
                    throw new ProviderRequestException("Invalid WAI image form field name.");
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
            }
            foreach (var image in request.ImageFiles ?? []) AddFile(form, "image", image);
            foreach (var image in request.Images ?? []) AddDataImage(form, "image", image.ImageUrl);
            if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
            else if (request.Mask is { } reference) AddDataImage(form, "mask", reference.ImageUrl);
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    private async Task<OpenAIImagesResponse> ReadImagesAsync(string path, HttpContent content, string? format, bool keepUrls,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (content)
        using (var client = CreateClient())
        {
            var key = ApiKey();
            var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
            var result = CompatibleImageGeneration.ReadResult(SafeResult(body, key), Id, format ?? "png", wrapProviderMetadata: true);
            if (!keepUrls)
            {
                using var delivery = CreateClient(Assets);
                await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
            }
            foreach (var image in result.Data!)
                if (image.B64Json is { } encoded && (!Base64.IsValid(encoded, out var length) || length == 0))
                    throw new JsonException("WAI returned invalid image content.");
            return result;
        }
    }

    private async IAsyncEnumerable<JsonElement> StreamImagesCoreAsync(string path, HttpContent content, string completed,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        var key = ApiKey();
        request.Headers.Authorization = new("Bearer", key);
        request.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(request, headers);
        using var client = CreateClient();
        using var response = await NativeHttp.SendAsync(client, request, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("WAI did not return an image event stream.");
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]") break;
            var frame = JsonSerializer.Deserialize<JsonElement>(data, Json);
            if (frame.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid WAI image event.");
            var type = String(frame, "type") ?? name;
            var fields = ToObject(frame);
            if (String(frame, "type") is null && type is not (null or "message")) fields["type"] = type;
            if (type == completed || type is "image_generation.partial_image" or "image_edit.partial_image")
            {
                var encoded = String(frame, "b64_json");
                if (string.IsNullOrEmpty(encoded) && String(frame, "url") is { Length: > 0 } url)
                {
                    using var delivery = CreateClient(Assets);
                    var asset = await PublicMediaDelivery.DownloadAsync(delivery, url, "image/png", ImageLimit, ct);
                    encoded = asset.Data;
                    fields["b64_json"] = encoded;
                    fields["output_format"] = asset.Mime[6..];
                }
                if (encoded is null || !Base64.IsValid(encoded, out var length) || length == 0 || length > ImageLimit)
                    throw new JsonException("WAI returned missing, invalid, or oversized image content.");
                fields.Remove("url");
            }
            yield return SafeResult(JsonSerializer.SerializeToElement(fields, Json), key, String(frame, "url"));
            if (type == completed || type == "error") yield break;
        }
        throw new IOException("WAI image stream ended before a completion event.");
    }
}
