using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class OpenCodeConsoleProvider : IImageModelRoutingProvider, IStreamingImagesProvider
{
    private const int ImageLimit = 32 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "stream", "image", "images", "mask" };

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => (await FindModelAsync(model, ct))?.Model.Type == "image";

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request.Model, ImageOptions(request, request.AdditionalProperties), null, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request.Model, ImageOptions(request, request.AdditionalProperties), request, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageEventsAsync(request.Model, ImageOptions(request, request.AdditionalProperties), null, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageEventsAsync(request.Model, ImageOptions(request, request.AdditionalProperties), request, headers, ct);

    private static JsonObject ImageOptions<T>(T request, Dictionary<string, JsonElement>? options)
    {
        var body = ToObject(JsonSerializer.SerializeToElement(NativeMediaOptions.Read(Id, options, ImageControls, legacyMetadata: true), Json));
        foreach (var field in JsonSerializer.SerializeToElement(request, Json).EnumerateObject())
            if (options?.ContainsKey(field.Name) != true) body[field.Name] = JsonNode.Parse(field.Value.GetRawText());
        foreach (var field in new[] { "stream", "images", "mask" }) body.Remove(field);
        return body;
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string model, JsonObject body, OpenAIImageEditRequest? edit,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (path, content) = await ImageRequestAsync(model, body, edit, false, ct);
        using (content)
        using (var client = CreateClient())
        using (var response = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", ApiKey(), headers, ct))
        {
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            var usage = Property(raw, "usage");
            var remaining = ImageLimit;
            OpenAIImagesResponse result;
            if (path.StartsWith("google/", StringComparison.Ordinal))
            {
                usage = Property(raw, "usageMetadata");
                result = new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = [] };
                foreach (var part in Array(Property(raw, "candidates")).SelectMany(candidate => Array(Property(Property(candidate, "content"), "parts"))))
                {
                    if (Property(part, "thought").ValueKind == JsonValueKind.True) continue;
                    var inline = Property(part, "inlineData");
                    if (String(inline, "mimeType") is not { } mime || !mime.StartsWith("image/", StringComparison.Ordinal)
                        || String(inline, "data") is not { Length: > 0 } data) continue;
                    CountImage(data);
                    result.OutputFormat ??= mime[6..];
                    result.Data.Add(new() { B64Json = data });
                }
            }
            else
            {
                var wire = ToObject(raw);
                var outputFormat = String(raw, "output_format");
                using var assets = CreateClient(Assets);
                foreach (var row in (wire["data"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var mime = row["mime_type"]?.GetValue<string>() ?? row["media_type"]?.GetValue<string>()
                        ?? (outputFormat ?? "png") switch { "jpeg" or "jpg" => "image/jpeg", "webp" => "image/webp", _ => "image/png" };
                    if (row["url"]?.GetValue<string>() is { Length: > 0 } url && body["response_format"]?.GetValue<string>() != "url")
                    {
                        var (data, returnedMime) = await PublicMediaDelivery.DownloadAsync(assets, url, mime, remaining, ct);
                        row["b64_json"] = data;
                        mime = returnedMime;
                        row.Remove("url");
                    }
                    if (row["b64_json"]?.GetValue<string>() is { Length: > 0 } bytes)
                    {
                        CountImage(bytes);
                        if (mime.StartsWith("image/", StringComparison.Ordinal)) outputFormat ??= mime[6..];
                    }
                }
                result = wire.Deserialize<OpenAIImagesResponse>(Json) ?? throw new JsonException("OpenCode returned no image response.");
                result.OutputFormat ??= outputFormat;
            }
            if (result.Data?.Any(row => row.B64Json is { Length: > 0 }) != true
                && !(String(JsonSerializer.SerializeToElement(body, Json), "response_format") == "url"
                    && Array(Property(raw, "data")).Any(row => String(row, "url") is { Length: > 0 })))
                throw new IOException("OpenCode returned no usable image.");
            var details = ToObject(raw);
            if (details["data"] is JsonArray rowsToClean)
                foreach (var row in rowsToClean.OfType<JsonObject>()) { row.Remove("b64_json"); row.Remove("url"); }
            details.Remove("candidates"); // Inline images are already carried by Data.
            var safe = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(details, Json), ApiKey());
            (result.AdditionalProperties ??= [])["providerMetadata"] = JsonSerializer.SerializeToElement(
                ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, safe), OpenCodeCost(raw)), Json);
            return ImageProviderUsage.Capture(result, safe, NativeHttp.SafeResponseMetadataHeaders(response), usage);

            void CountImage(string bytes)
            {
                if (!System.Buffers.Text.Base64.IsValid(bytes, out var length) || length == 0 || (remaining -= length) < 0)
                    throw new IOException("OpenCode returned invalid or oversized image data.");
            }
        }
    }

    private async IAsyncEnumerable<JsonElement> ImageEventsAsync(string model, JsonObject body, OpenAIImageEditRequest? edit,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (path, content) = await ImageRequestAsync(model, body, edit, true, ct);
        using (content)
        using (var client = CreateClient())
        using (var response = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", ApiKey(), headers, ct))
        {
            if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("OpenCode did not return an image event stream.");
            await foreach (var item in ReadOpenCodeEventsAsync(response, ct)) yield return item;
        }
    }

    private async Task<(string Path, HttpContent Content)> ImageRequestAsync(string model, JsonObject body, OpenAIImageEditRequest? edit, bool stream, CancellationToken ct)
    {
        var entry = await RequireModelAsync(model, "image", ct);
        var family = entry.Endpoints.GetValueOrDefault("images") ?? entry.Endpoints["generate-content"];
        var references = (edit?.Images ?? []).Select(image => image.ImageUrl is { Length: > 0 } url ? url
            : throw new ProviderRequestException("Image references must be URLs or inline images, not file IDs.")).ToList();
        var mask = edit?.Mask;
        var uploads = edit?.ImageFiles ?? [];

        if (stream && family is "xai/v1" or "openrouter/api/v1") throw new ProviderRequestException("This OpenCode image family does not stream.", 422);
        if (stream && family == "minimax/v1") body["response_format"] ??= "url";
        if (stream && family != "google/v1beta") body["stream"] = true;
        if (family == "openai/v1" && edit is not null || family == "minimax/v1" && uploads.Length > 0)
        {
            using var guard = new MultipartFormDataContentGuard();
            var form = guard.Content;
            if (family != "openai/v1" && (mask is not null || edit?.MaskFile is not null))
                throw new ProviderRequestException("MiniMax edits do not accept masks.");
            AddFields(form, body);
            foreach (var file in uploads) AddFile(form, "image[]", file);
            foreach (var value in references) AddDataImage(form, "image[]", value);
            if (edit?.MaskFile is { } upload) AddFile(form, "mask", upload);
            else if (mask is not null) AddDataImage(form, "mask", mask.ImageUrl);
            var limit = family == "openai/v1" ? 20 * 1024 * 1024 : ImageLimit;
            if (form.Headers.ContentLength > limit) throw new ProviderRequestException("The image upload exceeds the provider limit.", 413);
            return ($"{family}/images/edits", guard.Release());
        }

        if (mask is not null || edit?.MaskFile is not null) throw new ProviderRequestException("This OpenCode image family does not accept masks.");
        foreach (var file in uploads)
        {
            await using var input = file.OpenReadStream();
            var bytes = await BoundedBytesAsync(input, ImageLimit, ct);
            references.Add($"data:{file.ContentType};base64,{Convert.ToBase64String(bytes.AsSpan())}");
        }

        if (family == "google/v1beta")
        {
            var native = new JsonObject();
            foreach (var field in body.Where(p => p.Key is not ("model" or "prompt" or "n" or "size" or "aspect_ratio" or "seed" or "response_format" or "output_format")).ToArray())
                native[field.Key] = field.Value?.DeepClone();
            if (native["contents"] is null)
            {
                var parts = new JsonArray(new JsonObject { ["text"] = body["prompt"]?.DeepClone() });
                foreach (var data in references) parts.Add(GeminiInlineImage(data));
                native["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = parts });
            }
            var config = native["generationConfig"] as JsonObject;
            if (config is null) native["generationConfig"] = config = new();
            config["responseModalities"] ??= new JsonArray(JsonValue.Create("IMAGE"));
            if (body["seed"] is { } seed) config["seed"] ??= seed.DeepClone();
            if (body["aspect_ratio"] is { } ratio)
            {
                var image = config["imageConfig"] as JsonObject;
                if (image is null) config["imageConfig"] = image = new();
                image["aspectRatio"] ??= ratio.DeepClone();
            }
            return (GeminiPath(model, stream), JsonContent.Create(native, options: Json));
        }

        if (family == "openrouter/api/v1")
        {
            if (references.Count > 0) body["input_references"] = JsonSerializer.SerializeToNode(references.Select(url => new { type = "image_url", image_url = new { url } }), Json);
            return ($"{family}/images", JsonContent.Create(body, options: Json));
        }
        if (references.Count > 0 && family == "xai/v1")
        {
            if (references.Count == 1) body["image"] = new JsonObject { ["url"] = references[0] };
            else body["images"] = JsonSerializer.SerializeToNode(references.Select(url => new { url }), Json);
        }
        if (references.Count > 0 && family == "minimax/v1")
            body["images"] = JsonSerializer.SerializeToNode(references.Select(url => new { image_url = url }), Json);
        return ($"{family}/images/{(edit is null ? "generations" : "edits")}", JsonContent.Create(body, options: Json));
    }

    internal static JsonObject GeminiInlineImage(string data)
    {
        var separator = data.IndexOf(";base64,", StringComparison.Ordinal);
        if (!data.StartsWith("data:image/", StringComparison.Ordinal) || separator < 11)
            throw new ProviderRequestException("Gemini image input requires inline image bytes.");
        return new() { ["inlineData"] = new JsonObject { ["mimeType"] = data[5..separator], ["data"] = data[(separator + 8)..] } };
    }

    private sealed class MultipartFormDataContentGuard : IDisposable
    {
        private MultipartFormDataContent? content = new();
        internal MultipartFormDataContent Content => content!;
        internal MultipartFormDataContent Release() { var result = Content; content = null; return result; }
        public void Dispose() => content?.Dispose();
    }
}
