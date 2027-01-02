using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class IdeogramProviderRegistration
{
    public static IServiceCollection AddIdeogram(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, IdeogramProvider.Id, "https://api.ideogram.ai/");
        ProviderServiceCollectionExtensions.AddClient(services, IdeogramProvider.AssetClient, "https://ideogram.ai/");
        return services.AddProvider<IdeogramProvider>(IdeogramProvider.Id);
    }
}

internal sealed class IdeogramProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider, IImageProvider
{
    internal const string Id = "ideogram";
    internal const string AssetClient = "ideogram-assets";
    private const int MediaLimit = 25 * 1024 * 1024;
    private const int PreciseEditMediaLimit = 50 * 1024 * 1024;
    private const string V3 = "ideogram-v3", V4 = "ideogram-v4", V45 = "ideogram-v4.5", V46 = "ideogram-v4.6";
    private const string Transparent = V3 + "/generate-transparent", Reframe = V3 + "/reframe", Replace = V3 + "/replace-background", Upscale = "upscale";
    private const string RemoveBackground = "remove-background", UpscalePrefix = "upscale-";
    private static readonly (string Suffix, string Name)[] UpscaleModels =
    [
        ("auto", "Auto"), ("topaz-standard-2", "Topaz Standard 2"), ("topaz-text-refine", "Topaz Text Refine"), ("topaz-wonder-3-5", "Topaz Wonder 3.5"),
        ("topaz-wonder-4", "Topaz Wonder 4"), ("topaz-bloom-2", "Topaz Bloom 2"), ("topaz-redefine", "Topaz Redefine"), ("nano-banana-pro", "Nano Banana Pro")
    ];
    private static readonly (string Id, string Name)[] Models =
    [
        (V46, "Ideogram 4.6"), (V45, "Ideogram 4.5"), (V4, "Ideogram 4.0"), (V3, "Ideogram 3.0"), (Transparent, "Ideogram 3.0 Generate (Transparent Background)"),
        (Reframe, "Ideogram 3.0 Reframe"), (Replace, "Ideogram 3.0 Replace Background"), (Upscale, "Upscale"),
        (RemoveBackground, "Ideogram Remove Background"),
        .. UpscaleModels.Select(item => (UpscalePrefix + item.Suffix, "Upscale " + item.Name))
    ];
    private static bool IsImageTool(string model) => model == RemoveBackground
        || model.StartsWith(UpscalePrefix, StringComparison.Ordinal) && UpscaleModels.Any(item => item.Suffix == model[UpscalePrefix.Length..]);
    private static readonly string[] ReferenceFields = ["style_reference_images", "character_reference_images", "character_reference_images_mask"];

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var (id, name) in Models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new Model { Id = id, Name = name, Type = "image", OwnedBy = "Ideogram" };
        }
        await Task.CompletedTask;
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request.Model, request.Prompt, request.Size, request.N, request.Stream, request.AdditionalProperties,
            [], [], null, null, request.Style, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if ((request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) == 0)
            throw new ProviderRequestException("Ideogram edits require an input image.");
        return RunAsync(request.Model, request.Prompt, request.Size, request.N, request.Stream, request.AdditionalProperties,
            request.ImageFiles ?? [], request.Images ?? [], request.MaskFile, request.Mask, null, headers, ct);
    }

    private async Task<OpenAIImagesResponse> RunAsync(string model, string? prompt, string? size, int? n, bool? stream,
        Dictionary<string, JsonElement>? extensions, IFormFile[] uploads, OpenAIImageReference[] references,
        IFormFile? maskUpload, OpenAIImageReference? maskReference, string? style,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var mask = maskUpload is not null || maskReference is not null;
        var count = uploads.Length + references.Length;
        var tool = IsImageTool(model);
        var endpoint = (model, count > 0, mask) switch
        {
            (_, true, _) when tool => model == RemoveBackground ? "v2/image/remove-background/ideogram-1" : "v2/image/upscale/" + model[UpscalePrefix.Length..],
            (_, false, _) when tool => throw new ProviderRequestException("Ideogram image tools require an input image."),
            (V46, false, false) => "v2/image/generate/ideogram-4-6",
            (V46, true, false) => "v2/image/remix/ideogram-4-6",
            (V46, true, true) => "v2/image/precise-edit/ideogram-4-6",
            (V45, false, false) => "v2/image/generate/ideogram-4-5",
            (V45, true, false) => "v2/image/remix/ideogram-4-5",
            (V45, true, true) => "v2/image/precise-edit/ideogram-4-5",
            (V3, false, false) => "v1/ideogram-v3/generate",
            (V3, true, false) => "v1/ideogram-v3/remix",
            (V3, true, true) => "v1/edit",
            (V4, false, false) => "v1/ideogram-v4/generate",
            (V4, true, false) => "v1/ideogram-v4/remix",
            (Transparent, false, false) or (Reframe or Replace, true, _) => "v1/" + model,
            (Upscale, true, _) => Upscale,
            (V4, true, true) => throw new ProviderRequestException("Ideogram 4.0 does not provide a masked edit endpoint; use Ideogram 3.0, 4.5, or 4.6."),
            _ => throw new ProviderRequestException("The Ideogram model does not support the supplied inputs.")
        };
        var mediaLimit = endpoint == "v2/image/precise-edit/ideogram-4-6" || tool && model != RemoveBackground ? PreciseEditMediaLimit : MediaLimit;
        var key = RequiredKey(credentials, Id);
        var fields = Options(extensions);
        var warnings = new List<object>();
        void Ignore(string feature, string details) => warnings.Add(new { type = "unsupported", feature, details });
        void Drop(string field, string details)
        {
            if (fields.Remove(field)) Ignore(field, details);
        }

        if (n is { } requestedCount && fields["num_images"] is null) fields["num_images"] = requestedCount;
        if (style is not null && fields["style_type"] is null) fields["style_type"] = style;
        if (model is V45 or V46)
        {
            if (size is not (null or "auto" or "") && fields["size"] is null) fields["size"] = size;
            if (fields["size"] is null && fields.Remove("resolution", out var reso)) fields["size"] = reso;
        }
        else if (size is not (null or "auto" or "") && fields["resolution"] is null) fields["resolution"] = size;
        if (fields["aspect_ratio"] is JsonValue ratio && ratio.TryGetValue<string>(out var ratioText))
            fields["aspect_ratio"] = ratioText.Replace(':', 'x');

        var v3Edit = endpoint == "v1/edit";
        var preciseEdit = endpoint.StartsWith("v2/image/precise-edit/", StringComparison.Ordinal);
        if (mask && model == V4) Ignore("mask", "Ideogram 4.0 does not provide a masked edit endpoint; use Ideogram 3.0, 4.5, or 4.6.");
        else if (mask && !v3Edit && !preciseEdit) Ignore("mask", "The mask is not sent to the selected Ideogram endpoint.");
        if (model is not (V45 or V46) && !v3Edit && count > 1) Ignore("files", "This Ideogram operation accepts one input image; used the first.");
        if (model is V45 or V46)
        {
            if (count > 5) throw new ProviderRequestException($"{(model == V46 ? "Ideogram 4.6" : "Ideogram 4.5")} supports at most 5 input images.");
            if (mask && count > 4) throw new ProviderRequestException($"Masked {(model == V46 ? "Ideogram 4.6" : "Ideogram 4.5")} edits support at most 4 input images.");
            Drop("style_type", $"{(model == V46 ? "Ideogram 4.6" : "Ideogram 4.5")} does not use style_type.");
            Drop("resolution", $"{(model == V46 ? "Ideogram 4.6" : "Ideogram 4.5")} uses size.");
            if (fields["json_prompt"] is not null)
            {
                fields["prompt"] = fields["json_prompt"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : fields["json_prompt"];
                fields.Remove("json_prompt");
            }
        }
        if (model == V4)
        {
            Drop("seed", "Ideogram 4.0 does not accept a seed.");
            Drop("num_images", "Ideogram 4.0 returns one image.");
            Drop("aspect_ratio", "Use a supported resolution for Ideogram 4.0.");
            if (count == 0) Drop("image_weight", "Image weight applies only to remix.");
        }
        if (tool)
        {
            Drop("num_images", "Ideogram image tools return one image.");
            Drop("resolution", "Ideogram image tools keep the source aspect ratio.");
            Drop("size", "Ideogram image tools keep the source aspect ratio.");
            Drop("style_type", "Ideogram image tools do not use style_type.");
            Drop("aspect_ratio", "Ideogram image tools keep the source aspect ratio.");
            Drop("json_prompt", "Ideogram image tools do not accept structured prompts.");
        }
        if (model == Transparent) Drop("resolution", "Use an aspect ratio for transparent generation.");
        if (model == Reframe && (fields["resolution"] is not JsonValue resolution || !resolution.TryGetValue<string>(out var dimensions)
            || string.IsNullOrWhiteSpace(dimensions))) throw new ProviderRequestException("Ideogram reframe requires a resolution.");
        if (model != V4 || count > 0) Drop("json_prompt", "Structured prompts apply only to Ideogram 4.0 generation.");

        if (model == Upscale)
        {
            // The legacy upscale route takes options as JSON in a multipart field.
            if (fields.Remove("upscale", out var options) && options is not JsonObject)
                throw new ProviderRequestException("Ideogram upscale options must be an object.");
            var upscale = (JsonObject?)options ?? new JsonObject();
            if (!string.IsNullOrWhiteSpace(prompt) && upscale["prompt"] is null) upscale["prompt"] = prompt;
            foreach (var name in new[] { "resemblance", "detail", "magic_prompt_option", "num_images", "seed" })
                if (fields.Remove(name, out var value) && upscale[name] is null) upscale[name] = value;
            CheckCount(upscale["num_images"], stream);
            fields.Remove("resolution");
            fields["image_request"] = upscale;
        }
        else if (tool)
        {
            if (stream == true) throw new ProviderRequestException("Ideogram image tools do not support streaming.");
            if (model == RemoveBackground) { if (!string.IsNullOrWhiteSpace(prompt)) Ignore("prompt", "Background removal does not use a prompt."); }
            else if (!string.IsNullOrWhiteSpace(prompt) && fields["prompt"] is null) fields["prompt"] = prompt;
        }
        else
        {
            CheckCount(fields["num_images"], stream);
            if (model == Reframe)
            {
                if (!string.IsNullOrWhiteSpace(prompt)) Ignore("prompt", "Reframe only uses an image and resolution.");
            }
            else if (fields["json_prompt"] is not null)
            {
                if (!string.IsNullOrWhiteSpace(prompt)) Ignore("prompt", "Structured and text prompts are mutually exclusive; used the structured prompt.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Ideogram requires a prompt.");
                fields[model == V4 ? "text_prompt" : "prompt"] = prompt;
            }
        }

        using var form = new MultipartFormDataContent();
        foreach (var field in ReferenceFields)
        {
            if (!fields.Remove(field, out var value)) continue;
            if (model is V4 or Transparent or Upscale || tool || v3Edit) { Ignore(field, "The selected Ideogram operation does not accept reference images."); continue; }
            if (value is JsonArray array)
                foreach (var reference in array) AddReference(form, field, reference);
            else AddReference(form, field, value);
        }
        if (fields.Remove("style_codes", out var codes) && codes is JsonArray list)
        {
            foreach (var code in list)
                if (code is JsonValue value && value.TryGetValue<string>(out var text)) form.Add(new StringContent(text), "style_codes");
        }
        else if (codes is not null) fields["style_codes"] = codes;
        AddFields(form, fields);

        if (count > 0)
        {
            var sourceField = model == Upscale ? "image_file" : v3Edit ? "images" : "image";
            var referenceField = model is V45 or V46 ? "reference_images" : sourceField;
            foreach (var upload in uploads.Take(v3Edit ? uploads.Length : 1))
            {
                if (upload.Length is <= 0 || upload.Length > mediaLimit) throw new ProviderRequestException("Invalid Ideogram image upload size.");
                AddFile(form, sourceField, upload);
            }
            if (model is V45 or V46)
                foreach (var upload in uploads.Skip(1))
                {
                    if (upload.Length is <= 0 || upload.Length > mediaLimit) throw new ProviderRequestException("Invalid Ideogram image upload size.");
                    AddFile(form, referenceField, upload);
                }
            var maxInlineReferences = model is V45 or V46 ? Math.Max(0, (mask ? 4 : 5) - uploads.Length) : uploads.Length == 0 ? 1 : 0;
            var inline = references.Take(v3Edit ? references.Length : maxInlineReferences).ToArray();
            for (var index = 0; index < inline.Length; index++)
            {
                var reference = inline[index];
                if (reference.FileId is not null) throw new ProviderRequestException("Ideogram requires uploaded or inline image data, not a file ID.");
                var field = model is V45 or V46 && !v3Edit && uploads.Length == 0 && index == 0 ? sourceField : referenceField;
                AddInline(form, field, reference.ImageUrl, mediaLimit);
            }
            if ((v3Edit || preciseEdit) && maskUpload is { } file)
            {
                if (file.Length is <= 0 || file.Length > mediaLimit) throw new ProviderRequestException("Invalid Ideogram image upload size.");
                AddFile(form, "mask", file);
            }
            else if ((v3Edit || preciseEdit) && maskReference is { } inlineItem)
            {
                if (inlineItem.FileId is not null) throw new ProviderRequestException("Ideogram requires uploaded or inline mask image data, not a file ID.");
                AddInline(form, "mask", inlineItem.ImageUrl, mediaLimit);
            }
        }

        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
        message.Headers.Add("Api-Key", key);
        message.Headers.Accept.ParseAdd("application/json");
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return await ReadImagesAsync(root, size, stream == true, warnings, ct);
    }

    private static JsonObject Options(Dictionary<string, JsonElement>? extensions)
    {
        var fields = new JsonObject();
        if (extensions is null) return fields;
        foreach (var name in new[] { "provider_options", "providerOptions", Id })
        {
            if (!extensions.TryGetValue(name, out var value)) continue;
            var scope = name == Id ? value : Property(value, Id);
            if (scope.ValueKind == JsonValueKind.Object)
                foreach (var option in scope.EnumerateObject()) Add(option.Name, option.Value);
        }
        foreach (var (name, value) in extensions) Add(name, value);
        return fields;

        void Add(string name, JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Null || name.Length == 0 || !name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')
                || Sensitive(name) || name is Id or "provider_options" or "model" or "prompt" or "text_prompt" or "action" or "image" or "images" or "image_file"
                    or "image_request" or "mask" or "stream" or "partial_images" or "response_format" or "size" or "n") return;
            if (name is "json_prompt" or "upscale" or "style_codes" && value.ValueKind == JsonValueKind.String
                && value.GetString()?.TrimStart() is { Length: > 0 } text && text[0] is '{' or '[')
            {
                try { fields[name] = JsonNode.Parse(text); }
                catch (JsonException) { throw new ProviderRequestException($"Invalid Ideogram {name} JSON."); }
            }
            else fields[name] = Copy(value);
        }
    }

    private static void CheckCount(JsonNode? value, bool? stream)
    {
        if (value is null) return;
        if (value is not JsonValue scalar || !int.TryParse(scalar.ToString(), out var count) || count is < 1 or > 8)
            throw new ProviderRequestException("Ideogram image count must be between 1 and 8.");
        if (stream == true && count > 1) throw new ProviderRequestException("Ideogram image batches must be non-streaming.");
    }

    private static void AddReference(MultipartFormDataContent form, string field, JsonNode? value)
    {
        if (value is not JsonValue item || !item.TryGetValue<string>(out var image))
            throw new ProviderRequestException("Ideogram reference images must be base64 strings.");
        AddInline(form, field, image.StartsWith("data:", StringComparison.Ordinal) ? image : "data:image/png;base64," + image, MediaLimit);
    }

    private static void AddInline(MultipartFormDataContent form, string field, string? value, int mediaLimit)
    {
        if (value?.Length > ((mediaLimit + 2) / 3) * 4 + 64) throw new ProviderRequestException("Ideogram image exceeds the inline size limit.", 413);
        AddDataImage(form, field, value);
    }

    private async Task<OpenAIImagesResponse> ReadImagesAsync(JsonElement body, string? size, bool stream, List<object> warnings, CancellationToken ct)
    {
        var data = Property(body, "data");
        if (data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined && !string.IsNullOrWhiteSpace(String(body, "generation_id")))
            throw new ProviderRequestException("Ideogram asynchronous responses are not supported by this image contract. Omit async/webhook_url.");
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() is < 1 or > 8 || stream && data.GetArrayLength() != 1)
            throw new JsonException("Ideogram returned an invalid image count.");
        using var assetClient = clients.CreateClient(AssetClient);
        var images = new List<OpenAIImageData>();
        string? format = null;
        foreach (var item in data.EnumerateArray())
        {
            if (!Uri.TryCreate(String(item, "url"), UriKind.Absolute, out var asset) || asset.Scheme != Uri.UriSchemeHttps
                || !asset.IsDefaultPort || asset.UserInfo.Length != 0 || asset.Fragment.Length != 0
                || asset.Host is not ("ideogram.ai" or "www.ideogram.ai" or "cdn.ideogram.ai" or "images.ideogram.ai"))
                throw new JsonException("Ideogram did not return a trusted image URL.");
            // Only the provider request carries credentials. The asset client does not follow redirects.
            using var download = new HttpRequestMessage(HttpMethod.Get, asset);
            using var response = await NativeHttp.SendAsync(assetClient, download, ct);
            if (response.Content.Headers.ContentLength > MediaLimit) throw new JsonException("Ideogram image exceeds the inline size limit.");
            var mime = response.Content.Headers.ContentType?.MediaType;
            var actual = mime switch
            {
                "image/png" => "png",
                "image/jpeg" => "jpeg",
                "image/webp" => "webp",
                "image/gif" => "gif",
                null or "application/octet-stream" => Path.GetExtension(asset.AbsolutePath).ToLowerInvariant() switch
                { ".jpg" or ".jpeg" => "jpeg", ".webp" => "webp", ".gif" => "gif", _ => "png" },
                _ => throw new JsonException("Ideogram returned an unsupported image type.")
            };
            format ??= actual;
            if (format != actual) throw new JsonException("Ideogram returned inconsistent image formats.");
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            images.Add(new() { B64Json = await BoundedBase64Async(source, MediaLimit, ct), RevisedPrompt = String(item, "prompt") });
        }

        var extensions = new Dictionary<string, JsonElement>
        {
            ["providerMetadata"] = JsonSerializer.SerializeToElement(new JsonObject { [Id] = SafeMetadata(body) }, Json)
        };
        if (warnings.Count > 0) extensions["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        var created = Property(body, "created");
        return new()
        {
            Created = created.ValueKind == JsonValueKind.Number && created.TryGetInt64(out var timestamp)
                ? timestamp : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Data = images,
            OutputFormat = format,
            Size = size,
            AdditionalProperties = extensions
        };
    }

    private static JsonNode? SafeMetadata(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => new JsonObject(value.EnumerateObject().Where(field => !Sensitive(field.Name))
            .Select(field => KeyValuePair.Create(field.Name, SafeMetadata(field.Value)))),
        JsonValueKind.Array => new JsonArray(value.EnumerateArray().Select(SafeMetadata).ToArray()),
        JsonValueKind.String when value.GetString() is { } text && (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && (uri.Query.Length > 0 || uri.UserInfo.Length > 0)) => null,
        _ => Copy(value)
    };

    private static bool Sensitive(string name) => name.Replace("_", "").Replace("-", "").ToLowerInvariant() is
        "url" or "imageurl" or "b64json" or "authorization" or "apikey" or "token" or "accesstoken" or "cookie" or "setcookie";
}
