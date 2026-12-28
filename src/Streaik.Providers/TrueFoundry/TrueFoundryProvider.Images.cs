using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.TrueFoundry;

internal sealed partial class TrueFoundryProvider
{
    private const string Generation = "images/generations", Edit = "images/edits", Variation = "images/variations";

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImagePayload(request, false);
        using var content = JsonContent.Create(payload, options: Json);
        return await ReadImagesAsync(Generation, content, payload, headers, ct);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditImageAsync(request, headers, ct, primitive: false);

    internal async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct, bool primitive)
    {
        var variation = primitive && request.Images is { Length: 1 };
        var payload = ImagePayload(request, false);
        var warnings = new List<object>();
        if (primitive)
        {
            NormalizeImageSize(payload, variation, warnings);
            if (variation && !string.IsNullOrWhiteSpace(request.Prompt)) warnings.Add(new { type = "unsupported", feature = "prompt" });
            if (variation && request.Mask is not null) warnings.Add(new { type = "unsupported", feature = "mask" });
        }
        using var content = EditContent(request, payload, primitive, variation);
        var result = await ReadImagesAsync(variation ? Variation : Edit, content, payload, headers, ct);
        if (warnings.Count > 0) (result.AdditionalProperties ??= [])["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        return result;
    }

    internal async Task<OpenAIImagesResponse> GeneratePrimitiveImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ImagePayload(request, false);
        var warnings = new List<object>();
        NormalizeImageSize(payload, false, warnings);
        using var content = JsonContent.Create(payload, options: Json);
        var result = await ReadImagesAsync(Generation, content, payload, headers, ct);
        if (warnings.Count > 0) (result.AdditionalProperties ??= [])["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        return result;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var content = JsonContent.Create(ImagePayload(request, true), options: Json);
        await foreach (var frame in StreamImagesAsync(Generation, content, headers, ct)) yield return frame;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var content = EditContent(request, ImagePayload(request, true), false, false);
        await foreach (var frame in StreamImagesAsync(Edit, content, headers, ct)) yield return frame;
    }

    private static Dictionary<string, JsonElement> ImagePayload<T>(T request, bool stream)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        foreach (var name in payload.Keys.Where(name => name.Equals("image", StringComparison.OrdinalIgnoreCase)
            || name.Equals("image[]", StringComparison.OrdinalIgnoreCase) || name.Equals("mask_file", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(name);
        if (!stream)
        {
            payload.Remove("stream");
            payload.Remove("partial_images");
        }
        else if (NativeMediaOptions.StringOption(payload, "response_format") == "url")
            throw new ProviderRequestException("TrueFoundry image streaming requires inline output.", 422);
        return payload;
    }

    private static HttpContent EditContent(OpenAIImageEditRequest request, Dictionary<string, JsonElement> payload, bool primitive, bool variation)
    {
        if (!primitive && request.ImageFiles is not { Length: > 0 } && request.MaskFile is null)
            return JsonContent.Create(payload, options: Json);
        var form = new MultipartFormDataContent();
        try
        {
            var field = primitive ? "image" : "image[]";
            foreach (var (name, value) in payload)
            {
                if (name == "images" || name == "mask" && (primitive || request.MaskFile is not null)
                    || variation && name is "prompt" or "stream" or "partial_images") continue;
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
            }
            foreach (var file in request.ImageFiles ?? []) AddFile(form, field, file);
            if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
            if (primitive)
            {
                foreach (var image in request.Images ?? []) AddDataImage(form, field, image.ImageUrl);
                if (!variation && request.Mask is { } reference) AddDataImage(form, "mask", reference.ImageUrl);
            }
            else if (request.Images is { Length: > 0 }) throw new ProviderRequestException("Do not mix uploaded files and image references.");
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    private static void NormalizeImageSize(Dictionary<string, JsonElement> payload, bool variation, List<object> warnings)
    {
        if (payload.Remove("seed")) warnings.Add(new { type = "unsupported", feature = "seed" });
        if (!payload.Remove("aspect_ratio", out var ratio) || payload.ContainsKey("size")) return;
        var size = !variation && ratio.ValueKind == JsonValueKind.String ? ratio.GetString()?.Trim() switch
        {
            "1:1" => "1024x1024", "2:3" or "3:4" or "9:16" => "1024x1536", "3:2" or "4:3" or "16:9" => "1536x1024", _ => null
        } : null;
        if (size is null) warnings.Add(new { type = "unsupported", feature = "aspectRatio" });
        else NativeMediaOptions.Set(payload, "size", size);
    }

    private async Task<OpenAIImagesResponse> ReadImagesAsync(string path, HttpContent content, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var format = String(raw, "output_format") ?? String(raw, "format") ?? String(raw, "mime_type")
            ?? NativeMediaOptions.StringOption(payload, "output_format") ?? "png";
        if (format.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) format = format[6..];
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var explicitUrl = NativeMediaOptions.StringOption(payload, "response_format") == "url";
        var result = CompatibleImageGeneration.ReadResult(safe, Id, format, wrapProviderMetadata: true);
        if (!explicitUrl)
        {
            using var delivery = CreateClient(Assets);
            var assets = Array(Property(safe, "data")).Select(image => String(image, "url")).OfType<string>().ToArray();
            foreach (var item in result.Data!)
            {
#pragma warning disable CS0618 // Upstream may supply an inline image in the legacy URL slot.
                if (string.IsNullOrWhiteSpace(item.B64Json) && item.Url?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var attachment = EmbeddedAttachment.FromDataUrl(item.Url, null);
                    item.B64Json = Convert.ToBase64String(attachment.Bytes);
                    result.OutputFormat = attachment.MediaType[6..];
                }
#pragma warning restore CS0618
            }
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
            var additional = result.AdditionalProperties!;
            foreach (var name in additional.Keys.ToArray())
                additional[name] = NativeMediaOptions.SafeMediaResult(additional[name], key, assets);
        }
        return result;
    }

    private async IAsyncEnumerable<JsonElement> StreamImagesAsync(string path, HttpContent content, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        message.Headers.Accept.ParseAdd("text/event-stream");
        Bearer(key)(message.Headers);
        NativeHttp.ApplyHeaders(message, headers);
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("TrueFoundry did not return image events.");
        var completed = path == Edit ? "image_edit.completed" : "image_generation.completed";
        await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(upstream, ct))
        {
            if (data == "[DONE]") break;
            using var document = JsonDocument.Parse(data);
            var frame = NativeMediaOptions.SafeResult(document.RootElement, key);
            var type = String(frame, "type") ?? eventName;
            if (type == "error" || Property(frame, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new IOException("TrueFoundry image stream failed.");
            if (type is not null && String(frame, "type") is null)
            {
                var withType = ToObject(frame);
                withType["type"] = type;
                frame = JsonSerializer.SerializeToElement(withType, Json);
            }
            yield return frame;
            if (type == completed) yield break;
        }
        throw new IOException("TrueFoundry image stream ended without completion.");
    }
}
