using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.DeepInfra;

internal sealed partial class DeepInfraProvider : IImageModelRoutingProvider, IStreamingImagesProvider
{
    private const string Assets = "deepinfra-assets";
    private const int MaxImageBytes = 25 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "partial_images", "image", "image[]", "images", "mask", "n" };

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => await ResolveModelTypeAsync(model, ct) == "image";

    internal static bool AllowsEmptyImagePrompt(string model) => model.ToLowerInvariant() is "bria/enhance" or "bria/erase_foreground" or "bria/blur_background";

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = MediaPayload(request, ImageControls);
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, "v1/images/generations", payload, Bearer(ApiKey()), headers, Json, ct);
        return CompatibleImageGeneration.ReadResult(body, Id, request.OutputFormat ?? "png");
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleEditAsync(request, "v1/images/edits", headers, ct);

    private async Task<OpenAIImagesResponse> CompatibleEditAsync(OpenAIImageEditRequest request, string endpoint, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ImageFiles is not { Length: > 0 } && request.Images is not { Length: > 0 })
            throw new ProviderRequestException("DeepInfra image editing requires an image.");
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(MediaPayload(request, ImageControls)));
        var field = (request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) > 1 ? "image[]" : "image";
        foreach (var file in request.ImageFiles ?? []) AddFile(form, field, file);
        foreach (var image in request.Images ?? []) AddDataImage(form, field, image.ImageUrl);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        else if (request.Mask is { } reference) AddDataImage(form, "mask", reference.ImageUrl);
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, endpoint, form, "Bearer", ApiKey(), headers, ct);
        return CompatibleImageGeneration.ReadResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), Id, request.OutputFormat ?? "png");
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamCompletedAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamCompletedAsync(EditImageAsync(request, headers, ct), true, ct);

    private async IAsyncEnumerable<JsonElement> StreamCompletedAsync(Task<OpenAIImagesResponse> pending, bool edit, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await pending;
        await InlineImageUrlsAsync(result, ct);
        await foreach (var part in CompatibleImageGeneration.CompleteBatchAsync(Task.FromResult(result), edit, ct)) yield return part;
    }

    internal Task<OpenAIImagesResponse> GeneratePrimitiveImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (AllowsEmptyImagePrompt(request.Model) || request.Model.Equals("bria/expand", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("This DeepInfra Bria model requires an image to edit.");
        var fields = PrimitiveImagePayload(MediaPayload(request, ImageControls), null);
        fields.Remove("size");
        NativeMediaOptions.Set(fields, "prompt", request.Prompt);
        NativeMediaOptions.Set(fields, "num_results", request.N ?? 1);
        if (request.Size is { } size) NativeMediaOptions.Set(fields, "resolution", size);
        return InferImagesAsync(request.Model, request.OutputFormat, fields, headers, ct);
    }

    internal async Task<OpenAIImagesResponse> EditPrimitiveImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = request.Model.ToLowerInvariant();
        if (model is not ("bria/fibo" or "bria/enhance" or "bria/expand" or "bria/blur_background" or "bria/erase_foreground"))
        {
            var result = await CompatibleEditAsync(request, "v1/openai/images/edits", headers, ct);
            await InlineImageUrlsAsync(result, ct);
            return result;
        }

        var fields = PrimitiveImagePayload(MediaPayload(request, ImageControls), model switch { "bria/fibo" => "bria", "bria/enhance" => "bria_enhance", _ => null });
        fields.Remove("size");
        if ((request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0) != 1 || request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("DeepInfra Bria editing requires one inline image and does not accept a mask.");
        var image = request.ImageFiles is [var uploaded] ? await CompatibleImageGeneration.DataImageAsync(uploaded, ct) : request.Images![0].ImageUrl;
        if (image?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) != true) throw new ProviderRequestException("DeepInfra Bria requires inline image data.");
        NativeMediaOptions.Set(fields, "image", image);
        if (model is "bria/fibo" or "bria/expand") NativeMediaOptions.Set(fields, "prompt", request.Prompt);
        if (model == "bria/fibo")
        {
            NativeMediaOptions.Set(fields, "num_results", request.N ?? 1);
            if (request.Size is { } size) NativeMediaOptions.Set(fields, "resolution", size);
        }
        if (model == "bria/expand" && fields.Remove("aspect_ratio", out var ratio)) fields["aspct_ratio"] = ratio;
        return await InferImagesAsync(request.Model, request.OutputFormat, fields, headers, ct);
    }

    private async Task<OpenAIImagesResponse> InferImagesAsync(string model, string? format, Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, InferencePath(model), fields, Bearer(ApiKey()), headers, Json, ct);
        if (Property(body, "data").ValueKind == JsonValueKind.Array)
        {
            var compatible = CompatibleImageGeneration.ReadResult(body, Id, format ?? "png");
            await InlineImageUrlsAsync(compatible, ct);
            return compatible;
        }
        var mime = "image/" + (format ?? "png");
        var images = new List<OpenAIImageData>();
        using var delivery = CreateClient(Assets);
        foreach (var entry in Array(Property(body, "images")).Take(10))
        {
            if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { Length: > 0 } value) continue;
            var (data, type) = await InlineMediaAsync(delivery, value, mime, MaxImageBytes, ct);
            images.Add(new() { B64Json = data });
            mime = type;
        }
        if (images.Count == 0) throw new JsonException("DeepInfra returned no images.");
        var raw = ToObject(body);
        raw.Remove("images");
        return new() { Data = images, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = mime[6..],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, raw), Json) } };
    }

    private async Task InlineImageUrlsAsync(OpenAIImagesResponse result, CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
#pragma warning disable CS0618 // Legacy upstream delivery can be a URL; translated results are inline.
        foreach (var image in result.Data ?? [])
        {
            if (string.IsNullOrWhiteSpace(image.B64Json) && image.Url is { Length: > 0 } url)
            {
                var (data, mime) = await InlineMediaAsync(delivery, url, "image/" + (result.OutputFormat ?? "png"), MaxImageBytes, ct);
                image.B64Json = data;
                result.OutputFormat = mime[6..];
            }
            image.Url = null;
        }
#pragma warning restore CS0618
    }

    private static Dictionary<string, JsonElement> PrimitiveImagePayload(Dictionary<string, JsonElement>? extra, string? section)
    {
        var controls = new HashSet<string>(ImageControls, StringComparer.OrdinalIgnoreCase) { "bria", "bria_enhance" };
        var all = NativeMediaOptions.Read(Id, extra, ImageControls);
        var fields = NativeMediaOptions.Read(Id, all, controls);
        foreach (var (name, value) in all.Where(field => field.Key.ToLowerInvariant() is "bria" or "bria_enhance"))
        {
            if (value.ValueKind == JsonValueKind.Null) continue;
            if (value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"'{name}' must be an object.");
            if (!name.Equals(section, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var (key, item) in NativeMediaOptions.Read(Id, value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value), controls))
            {
                var field = key.ToLowerInvariant();
                var valid = field switch
                {
                    "speed" or "structured_prompt" or "resolution" => item.ValueKind is JsonValueKind.String or JsonValueKind.Null,
                    "preserve_alpha" or "visual_input_content_moderation" or "visual_output_content_moderation" => item.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null,
                    "steps_num" => item.ValueKind == JsonValueKind.Null || item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out _),
                    _ => true
                };
                if (!valid) throw new ProviderRequestException($"Invalid DeepInfra Bria option '{key}'.");
                if (field is "speed" or "structured_prompt" or "resolution" or "steps_num" or "preserve_alpha" or "visual_input_content_moderation" or "visual_output_content_moderation")
                {
                    if (item.ValueKind == JsonValueKind.Null || item.ValueKind == JsonValueKind.String && item.GetString() == "") fields.Remove(field);
                    else NativeMediaOptions.Set(fields, field, item);
                }
                else fields[key] = item;
            }
        }
        return fields;
    }

    private static Dictionary<string, JsonElement> MediaPayload<T>(T request, HashSet<string> controls)
    {
        var fields = ToObject(request).Deserialize<Dictionary<string, JsonElement>>(Json)!;
        var payload = NativeMediaOptions.Read(Id, fields, controls);
        foreach (var name in controls)
            if (name is "model" or "prompt" or "input" or "n" && fields.TryGetValue(name, out var value)) payload[name] = value;
        return payload;
    }

    private static async Task<(string Data, string Mime)> InlineMediaAsync(HttpClient delivery, string value, string fallback, int limit, CancellationToken ct)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
            return await PublicMediaDelivery.DownloadAsync(delivery, value, fallback, limit, ct);
        var mime = fallback;
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma < 13 || !value.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw new JsonException("Invalid provider media data URL.");
            mime = value[5..(comma - 7)].ToLowerInvariant();
            if (!mime.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase)) throw new JsonException("Unexpected provider media type.");
            value = value[(comma + 1)..];
        }
        if (value.Length > ((limit + 2) / 3) * 4) throw new ProviderRequestException("Media exceeds the gateway's inline size limit.", 413);
        if (!System.Buffers.Text.Base64.IsValid(value)) throw new JsonException("Invalid provider base64 media.");
        return (value, mime);
    }
}
