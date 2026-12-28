using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OrqRouter;

internal sealed partial class OrqRouterProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "stream", "partial_images", "image", "image[]", "images", "files", "mask", "mask_file"
    };

    internal static bool IsVariation(string? prompt, int count, bool hasMask)
        => count == 1 && string.IsNullOrWhiteSpace(prompt) && !hasMask;

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => GenerateAsync(request, inline: false, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => EditAsync(request, inline: false, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateAsync(request, inline: true, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditAsync(request, inline: true, headers, ct), edit: true, ct);

    private async Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, bool inline,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("Image generation requires a prompt.");
        var fields = ImageFields(request, inline);
        using var content = JsonContent.Create(fields, options: Json);
        return await ReadImagesAsync("images/generations", content, fields, headers, ct);
    }

    private async Task<OpenAIImagesResponse> EditAsync(OpenAIImageEditRequest request, bool inline,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var count = (request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0);
        if (count is < 1 or > 16) throw new ProviderRequestException("OrqRouter requires one to sixteen input images.");
        var variation = IsVariation(request.Prompt, count, request.Mask is not null || request.MaskFile is not null);
        if (!variation && string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("Image editing requires a prompt.");
        if (request.Mask is not null && request.MaskFile is not null) throw new ProviderRequestException("Supply only one image mask.");
        var fields = ImageFields(request, inline);
        if (variation) fields.Remove("prompt");

        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image", file);
        foreach (var reference in request.Images ?? []) AddReference(form, "image", reference);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        if (request.Mask is { } referenceMask) AddReference(form, "mask", referenceMask);
        return await ReadImagesAsync(variation ? "images/variations" : "images/edits", form, fields, headers, ct);

        static void AddReference(MultipartFormDataContent form, string name, OpenAIImageReference reference)
        {
            if (reference.FileId is not null) throw new ProviderRequestException("OrqRouter requires image uploads or inline image data, not file IDs.");
            AddDataImage(form, name, reference.ImageUrl);
        }
    }

    private static Dictionary<string, JsonElement> ImageFields<T>(T request, bool inline)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: ImageOutputOptions);
        foreach (var name in fields.Keys.Where(ImageControls.Contains).ToArray()) fields.Remove(name);
        if (inline && NativeMediaOptions.StringOption(fields, "response_format") == "url") fields.Remove("response_format");
        if (fields.Remove("aspect_ratio", out var ratio) && !fields.ContainsKey("size") && ratio.ValueKind == JsonValueKind.String)
        {
            var size = ratio.GetString()?.Trim() switch
            {
                "1:1" => "1024x1024", "2:3" or "3:4" or "9:16" => "1024x1536", "3:2" or "4:3" or "16:9" => "1536x1024", _ => null
            };
            if (size is not null) NativeMediaOptions.Set(fields, "size", size);
        }
        return fields;
    }

    private static readonly HashSet<string> ImageOutputOptions = new(StringComparer.Ordinal)
        { "response_format", "output_format", "quality", "background", "output_compression", "moderation", "style" };

    private async Task<OpenAIImagesResponse> ReadImagesAsync(string path, HttpContent content, Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
        var body = ToObject(NativeMediaOptions.SafeResult(raw, key));
        var format = String(raw, "output_format") ?? NativeMediaOptions.StringOption(fields, "output_format") ?? "png";
        var assets = new List<string>();
        if (body["data"] is JsonArray rows)
            foreach (var item in rows.OfType<JsonObject>())
            {
                string? value = null;
                foreach (var name in new[] { "b64_json", "url", "image", "data" })
                {
                    if (item[name] is JsonValue scalar && scalar.TryGetValue<string>(out var asset) && !string.IsNullOrWhiteSpace(asset))
                    {
                        value ??= asset;
                        assets.Add(asset);
                    }
                    item.Remove(name);
                }
                if (value is null) continue;
                if (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                {
                    var attachment = EmbeddedAttachment.FromDataUrl(value, null);
                    item["b64_json"] = Convert.ToBase64String(attachment.Bytes);
                    format = attachment.MediaType[6..];
                }
                else item[Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" ? "url" : "b64_json"] = value;
            }
        var result = CompatibleImageGeneration.ReadResult(JsonSerializer.SerializeToElement(body, Json), Id, format, wrapProviderMetadata: true);
        result.Size ??= NativeMediaOptions.StringOption(fields, "size");
        if (NativeMediaOptions.StringOption(fields, "response_format") != "url")
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        foreach (var name in result.AdditionalProperties!.Keys.ToArray())
            result.AdditionalProperties[name] = NativeMediaOptions.SafeMediaResult(result.AdditionalProperties[name], key, assets);
        return result;
    }
}
