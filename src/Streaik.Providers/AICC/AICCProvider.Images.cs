using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AICCProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "images", "mask", "stream", "x-subscription-token", "X-Hume-Api-Key" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunImageAsync(Plan(request), headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunImageAsync(Plan(request), headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamImageAsync(Plan(request), headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamImageAsync(Plan(request), headers, ct);

    private static ImagePlan Plan(OpenAIImageGenerationRequest request)
        => new(request.Model, request.Prompt, request.N, request.Size, request.OutputFormat, request.ResponseFormat,
            ImageOptions(request, request.AdditionalProperties), null);

    private static ImagePlan Plan(OpenAIImageEditRequest request)
        => new(request.Model, request.Prompt, request.N, request.Size, request.OutputFormat, null,
            ImageOptions(request, request.AdditionalProperties), request);

    private static JsonObject ImageOptions<T>(T request, IReadOnlyDictionary<string, JsonElement>? options)
    {
        var typed = ToObject(request);
        foreach (var name in options?.Keys ?? Enumerable.Empty<string>()) typed.Remove(name);
        foreach (var name in ImageFields) typed.Remove(name);
        var fields = new JsonObject();
        foreach (var (name, value) in NativeMediaOptions.Read(Id, options, ImageFields)) fields[name] = Copy(value);
        foreach (var (name, value) in typed) fields[name] = value?.DeepClone();
        return fields;
    }

    private async Task<OpenAIImagesResponse> RunImageAsync(ImagePlan plan, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        using var assets = CreateClient(Assets);
        using var request = await BuildImageRequestAsync(plan, assets, false, ct);
        request.Headers.Authorization = new("Bearer", key);
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (Property(raw, "data").ValueKind == JsonValueKind.Array && Array(Property(raw, "data")).All(item =>
            String(item, "b64_json") is { Length: > 0 } || String(item, "url") is { Length: > 0 }))
        {
            var normalized = ToObject(raw);
            var fallback = plan.OutputFormat ?? Text(plan.Options, "output_format") ?? "png";
            foreach (var image in normalized["data"]!.AsArray().OfType<JsonObject>())
            {
                if (string.IsNullOrWhiteSpace(Text(image, "b64_json")) && Text(image, "url") is { } url)
                {
                    var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, ImageMime(fallback), ImageLimit, ct);
                    if (data.Length == 0 || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("AICC returned an invalid image asset.");
                    image["b64_json"] = data;
                    fallback = ImageFormat(mime) ?? fallback;
                }
                image.Remove("url");
            }
            return CompatibleImageGeneration.ReadResult(JsonSerializer.SerializeToElement(normalized, Json), Id, fallback);
        }

        var images = new List<OpenAIImageData>();
        var format = plan.OutputFormat ?? Text(plan.Options, "output_format") ?? "png";
        foreach (var part in ImageParts(raw))
        {
            var inline = Property(part, "inlineData");
            if (inline.ValueKind != JsonValueKind.Object) inline = Property(part, "inline_data");
            if (String(inline, "data") is { Length: > 0 } encoded)
            {
                format = ImageFormat(String(inline, "mimeType") ?? String(inline, "mime_type")) ?? format;
                images.Add(new() { B64Json = encoded });
            }
            else if ((String(part, "image") ?? String(part, "url")) is { Length: > 0 } url)
            {
                if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var (mime, data) = ParseImageData(url);
                    format = ImageFormat(mime) ?? format;
                    images.Add(new() { B64Json = data });
                }
                else
                {
                    var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, ImageMime(format), ImageLimit, ct);
                    if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new IOException("AICC returned a non-image asset.");
                    images.Add(new() { B64Json = data });
                    format = ImageFormat(mime) ?? format;
                }
            }
        }
        if (images.Count == 0) throw new JsonException("AICC returned no usable images.");
        var usage = Property(raw, "usageMetadata");
        if (usage.ValueKind != JsonValueKind.Object) usage = Property(raw, "usage");
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = format, Data = images,
            Usage = usage.ValueKind == JsonValueKind.Object ? new OpenAIImageUsage
            { InputTokens = Tokens(usage, "promptTokenCount", "input_tokens"), OutputTokens = Tokens(usage, "candidatesTokenCount", "output_tokens"),
                TotalTokens = Tokens(usage, "totalTokenCount", "total_tokens") } : null,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, WithoutInlineImages(Copy(raw))), Json) } };
    }

    private async IAsyncEnumerable<JsonElement> StreamImageAsync(ImagePlan plan, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (plan.Family != "openai")
        {
            if (plan.N is > 1) throw new ProviderRequestException("AICC image streaming requires a single output for this model family.");
            yield return NativeMediaOptions.CompletedImage(await RunImageAsync(plan with { ResponseFormat = "b64_json" }, headers, ct), plan.Edit is not null);
            yield break;
        }
        var key = ApiKey();
        using var client = CreateClient();
        using var assets = CreateClient(Assets);
        using var request = await BuildImageRequestAsync(plan, assets, true, ct);
        request.Headers.Authorization = new("Bearer", key);
        request.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        await foreach (var frame in NativeHttp.ReadSseAsync<JsonElement>(response, Json,
            frame => String(frame, "type") is "image_generation.completed" or "image_edit.completed" or "error", ct)) yield return frame;
    }

    private static async Task<HttpRequestMessage> BuildImageRequestAsync(ImagePlan plan, HttpClient assets, bool stream, CancellationToken ct)
    {
        var fields = (JsonObject)plan.Options.DeepClone();
        fields.Remove("family");
        var editing = plan.Edit is not null;
        var path = editing ? "v1/images/edits" : "v1/images/generations";
        fields["model"] = plan.Model;
        fields["prompt"] = plan.Prompt;
        fields["response_format"] = plan.ResponseFormat ?? Text(fields, "response_format") ?? "b64_json";
        if (plan.Family == "openai")
        {
            if (stream) fields["stream"] = true;
            else fields.Remove("partial_images");
            if (!editing) return Post(path, fields);
            var form = new MultipartFormDataContent();
            try
            {
                AddFields(form, fields);
                var edit = plan.Edit!;
                NeedImages(edit);
                foreach (var file in edit.ImageFiles ?? []) AddFile(form, "image", file);
                foreach (var reference in edit.Images ?? []) await AddImageAsync(form, "image", reference.ImageUrl, assets, ct);
                if (edit.MaskFile is { } mask) AddFile(form, "mask", mask);
                if (edit.Mask is { } referenceMask) await AddImageAsync(form, "mask", referenceMask.ImageUrl, assets, ct);
                return new HttpRequestMessage(HttpMethod.Post, path) { Content = form };
            }
            catch { form.Dispose(); throw; }
        }

        fields.Remove("partial_images");
        var inputs = new List<string>();
        if (plan.Edit is { } imageEdit)
        {
            NeedImages(imageEdit);
            if (imageEdit.Mask is not null || imageEdit.MaskFile is not null)
                throw new ProviderRequestException($"AICC {plan.Family} image edits do not support masks.");
            foreach (var file in imageEdit.ImageFiles ?? [])
            {
                if (!file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("An image upload is required.");
                await using var image = file.OpenReadStream();
                inputs.Add($"data:{file.ContentType};base64,{await BoundedBase64Async(image, ImageLimit, ct)}");
            }
            foreach (var reference in imageEdit.Images ?? [])
                inputs.Add(reference.ImageUrl ?? throw new ProviderRequestException("AICC image edits require uploaded files or image URLs."));
        }
        if (plan.Family == "volcengine")
        {
            if (inputs.Count == 1) fields["image"] = inputs[0];
            else if (inputs.Count > 1) fields["image"] = JsonSerializer.SerializeToNode(inputs);
            return Post("v1/images/generations", fields);
        }

        if (plan.Family == "qwen")
        {
            var items = new JsonArray(inputs.Select(input => (JsonNode)new JsonObject { ["image"] = input }).ToArray());
            items.Add(new JsonObject { ["text"] = plan.Prompt });
            var body = new JsonObject { ["model"] = plan.Model };
            var input = MoveObject(fields, body, "input");
            input["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = items });
            var parameters = MoveObject(fields, body, "parameters");
            foreach (var (name, value) in fields)
                if (name is not ("model" or "prompt" or "response_format" or "output_format") && !parameters.ContainsKey(name))
                    parameters[name] = value?.DeepClone();
            return Post(path, body);
        }

        var parts = new JsonArray(new JsonObject { ["text"] = plan.Prompt });
        foreach (var input in inputs)
        {
            var (mime, data) = input.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? ParseImageData(input)
                : await DownloadInlineImageAsync(assets, input, ct);
            parts.Add(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = mime, ["data"] = data } });
        }
        var gemini = new JsonObject { ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = parts }) };
        var config = MoveObject(fields, gemini, "generationConfig");
        fields.Remove("responseModalities", out var modalities);
        config["responseModalities"] ??= modalities ?? new JsonArray("TEXT", "IMAGE");
        var imageConfig = ObjectField(config, "imageConfig");
        imageConfig["aspectRatio"] ??= Text(fields, "aspectRatio") ?? Text(fields, "aspect_ratio");
        imageConfig["imageSize"] ??= Text(fields, "imageSize") ?? plan.Size;
        foreach (var (name, value) in fields)
            if (name is not ("model" or "prompt" or "response_format" or "output_format" or "size" or "n" or "aspectRatio" or "aspect_ratio" or "imageSize") && !gemini.ContainsKey(name))
                gemini[name] = value?.DeepClone();
        var model = plan.Model.StartsWith("models/", StringComparison.Ordinal) ? plan.Model[7..] : plan.Model;
        if (model is "." or ".." || model.Length == 0) throw new ProviderRequestException("Invalid AICC Gemini model.");
        return Post($"v1beta/models/{Uri.EscapeDataString(model)}:generateContent", gemini);
    }

    private static JsonObject MoveObject(JsonObject source, JsonObject target, string name)
    {
        if (source.Remove(name, out var value)) target[name] = value;
        return ObjectField(target, name);
    }

    private static HttpRequestMessage Post(string path, JsonObject body) => new(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: Json) };

    private static async Task AddImageAsync(MultipartFormDataContent form, string field, string? url, HttpClient assets, CancellationToken ct)
    {
        if (url is null) throw new ProviderRequestException("AICC requires an image URL or upload.");
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) { AddDataImage(form, field, url); return; }
        var (mime, data) = await DownloadInlineImageAsync(assets, url, ct);
        AddFile(form, field, new MemoryStream(Convert.FromBase64String(data), writable: false), mime, $"{field}.{ImageFormat(mime) ?? "png"}");
    }

    private static async Task<(string Mime, string Data)> DownloadInlineImageAsync(HttpClient assets, string url, CancellationToken ct)
    {
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, "image/png", ImageLimit, ct);
        if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new IOException("AICC image input is not an image.");
        return (mime, data);
    }

    private static (string Mime, string Data) ParseImageData(string value)
    {
        var index = value.IndexOf(',');
        if (index < 6 || !value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || !value[..index].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) || value.Length - index > ((ImageLimit + 2) / 3) * 4 + 1)
            throw new ProviderRequestException("AICC requires a valid inline image.");
        return (value[5..(index - 7)], value[(index + 1)..]);
    }

    private static void NeedImages(OpenAIImageEditRequest request)
    {
        if (request.ImageFiles is not { Length: > 0 } && request.Images is not { Length: > 0 })
            throw new ProviderRequestException("AICC image edits require source images.");
    }

    private static IEnumerable<JsonElement> ImageParts(JsonElement root)
    {
        foreach (var candidate in Array(Property(root, "candidates")))
            foreach (var part in Array(Property(Property(candidate, "content"), "parts"))) yield return part;
        var output = Property(root, "output");
        foreach (var result in Array(Property(output, "results"))) yield return result;
        foreach (var choice in Array(Property(output, "choices")))
            foreach (var part in Array(Property(Property(choice, "message"), "content"))) yield return part;
    }

    private static JsonNode? WithoutInlineImages(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (obj.ContainsKey("mime_type") || obj.ContainsKey("mimeType")) obj.Remove("data");
            if (Text(obj, "image")?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) == true) obj.Remove("image");
            foreach (var (_, value) in obj) WithoutInlineImages(value);
        }
        else if (node is JsonArray array) foreach (var value in array) WithoutInlineImages(value);
        return node;
    }

    private static string? Text(JsonObject obj, string name) => obj[name] is JsonValue node && node.TryGetValue<string>(out var text) ? text : null;
    private static int? Tokens(JsonElement usage, params string[] fields) => fields.Select(field => Property(usage, field))
        .Where(value => value.ValueKind == JsonValueKind.Number).Select(value => value.TryGetInt32(out var count) ? (int?)count : null).FirstOrDefault();
    private static string? ImageFormat(string? mime) => mime?.ToLowerInvariant() switch
    { "image/jpeg" => "jpeg", "image/png" => "png", "image/webp" => "webp", "image/gif" => "gif", _ => null };
    private static string ImageMime(string? outputFormat) => outputFormat is "jpg" or "jpeg" ? "image/jpeg" : $"image/{outputFormat ?? "png"}";

    private sealed record ImagePlan(string Model, string Prompt, int? N, string? Size, string? OutputFormat, string? ResponseFormat,
        JsonObject Options, OpenAIImageEditRequest? Edit)
    {
        public string Family => Text(Options, "family")?.Trim().ToLowerInvariant() switch
        {
            "openai" => "openai", "gemini" => "gemini", "qwen" => "qwen", "volcengine" => "volcengine",
            null => Contains(Model, "gemini", "nano-banana") ? "gemini" : Contains(Model, "seedream", "doubao", "volc") ? "volcengine"
                : Contains(Model, "qwen", "wan") ? "qwen" : "openai",
            _ => throw new ProviderRequestException("Unsupported AICC image family.")
        };
    }
}
