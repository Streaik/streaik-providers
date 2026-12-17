using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class QuiverAIProviderRegistration
{
    public static IServiceCollection AddQuiverAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "quiverai", "https://api.quiver.ai/v1/");
        PublicMediaDelivery.AddClient(services, "quiverai-assets");
        return services.AddProvider<QuiverAIProvider>("quiverai");
    }
}

internal sealed partial class QuiverAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IImageProvider, IStreamingImagesProvider
{
    internal const string Id = "quiverai";
    private const int ImageLimit = 20 * 1024 * 1024;
    private const string Generation = "svgs/generations";
    private const string Vectorization = "svgs/vectorizations";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "n", "size", "stream", "image", "images", "files", "mask", "endpoint", "operation",
        "response_format", "output_format", "partial_images"
    };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (path, body) = GenerationPayload(request, false);
        await ApplySamplingAsync(path, body, ct);
        return await RunAsync(path, body, request.Size, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (path, body) = await EditPayload(request, false, ct);
        await ApplySamplingAsync(path, body, ct);
        return await RunAsync(path, body, request.Size, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (path, body) = GenerationPayload(request, true);
        await ApplySamplingAsync(path, body, ct);
        await foreach (var frame in StreamAsync(path, body, request.Size, false, headers, ct)) yield return frame;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (path, body) = await EditPayload(request, true, ct);
        await ApplySamplingAsync(path, body, ct);
        await foreach (var frame in StreamAsync(path, body, request.Size, true, headers, ct))
            yield return frame;
    }

    private async Task<OpenAIImagesResponse> RunAsync(string path, Dictionary<string, JsonElement> body, string? size,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var root = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, path, body,
            NativeHttp.Bearer(key), headers, Json, ct);
        CheckError(root);
        using var delivery = clients.CreateClient("quiverai-assets");
        var outputs = new List<OpenAIImageData>();
        var assets = new List<string>();
        var data = Property(root, "data");
        var remaining = ImageLimit;
        foreach (var item in data.ValueKind == JsonValueKind.Array ? Array(data) : [root])
        {
            if (SvgValue(item) is { } asset) assets.Add(asset);
            if (await SvgBase64Async(item, delivery, remaining, ct) is not { } image) continue;
            remaining -= Base64Size(image);
            outputs.Add(new() { B64Json = image });
        }
        if (outputs.Count == 0) throw new IOException("QuiverAI did not return an SVG image.");
        return new OpenAIImagesResponse
        {
            Created = Created(root), Data = outputs, OutputFormat = "svg", Size = size, Usage = Usage(root),
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(
                NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(root, key, assets)), Json) }
        };
    }

    private async IAsyncEnumerable<JsonElement> StreamAsync(string path, Dictionary<string, JsonElement> body, string? size, bool edit,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: Json) };
        var key = RequiredKey(credentials, Id);
        NativeHttp.Bearer(key)(request.Headers);
        request.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new IOException("Expected a QuiverAI event stream.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var delivery = clients.CreateClient("quiverai-assets");
        await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (frame.Data == "[DONE]" || frame.EventType == "done") yield break;
            if (string.Equals(frame.EventType, "error", StringComparison.OrdinalIgnoreCase)) throw new IOException("QuiverAI image stream failed.");
            if (frame.EventType is not ("draft" or "content" or "message")) continue;
            var root = JsonSerializer.Deserialize<JsonElement>(frame.Data, Json);
            CheckError(root);
            if (frame.EventType == "message" || await SvgBase64Async(root, delivery, ImageLimit, ct) is not { } image) continue;
            var nested = Property(root, "data");
            var index = Property(root, "index");
            if (index.ValueKind == JsonValueKind.Undefined) index = Property(nested, "index");
            var partialIndex = index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var parsed) ? parsed : 0;
            OpenAIImageStreamEventBase part = (frame.EventType, edit) switch
            {
                ("draft", true) => new OpenAIImageEditPartialImage { B64Json = image, PartialImageIndex = partialIndex },
                ("draft", false) => new OpenAIImageGenerationPartialImage { B64Json = image, PartialImageIndex = partialIndex },
                (_, true) => new OpenAIImageEditCompleted { B64Json = image, Usage = Usage(root) ?? Usage(nested) },
                _ => new OpenAIImageGenerationCompleted { B64Json = image, Usage = Usage(root) ?? Usage(nested) }
            };
            part.CreatedAt = Created(root);
            part.Size = size;
            part.OutputFormat = "svg";
            var wire = (JsonObject)JsonSerializer.SerializeToNode(part, part.GetType(), Json)!;
            var asset = SvgValue(root);
            var safe = NativeMediaOptions.SafeMediaResult(root, key, asset is null ? [] : [asset]);
            wire["providerMetadata"] = JsonSerializer.SerializeToNode(NativeMediaOptions.Metadata(Id, safe), Json);
            yield return JsonSerializer.SerializeToElement(wire, Json);
        }
        throw new IOException("QuiverAI did not finish its image stream.");
    }

    private static (string Path, Dictionary<string, JsonElement> Body) GenerationPayload(OpenAIImageGenerationRequest request, bool stream)
    {
        var (operation, _) = SplitModel(request.Model);
        var body = CommonPayload(request.Model, request.Size, request.AdditionalProperties, stream);
        if (operation == IconGenerate)
        {
            KeepFields(body, "attributes", "auto_crop", "reasoning_effort", "settings", "style", "subjects");
            if (!string.IsNullOrWhiteSpace(request.Prompt)) NativeMediaOptions.Set(body, "prompt", request.Prompt);
            if (body.GetValueOrDefault("subjects") is not { ValueKind: JsonValueKind.Array } subjects || subjects.GetArrayLength() is < 1 or > 9)
                throw new ProviderRequestException("QuiverAI icon generation requires one to nine subjects.");
            return (IconGeneration, body);
        }
        if (operation is not (null or SvgGenerate)) throw new ProviderRequestException("Use the image edit endpoint for this QuiverAI operation.", 422);
        if (operation == SvgGenerate) KeepFields(body, "attributes", "max_output_tokens", "presence_penalty", "temperature", "top_p", "instructions", "reasoning_effort", "references");
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("QuiverAI generation requires a prompt.");
        body["prompt"] = JsonSerializer.SerializeToElement(request.Prompt);
        body["n"] = JsonSerializer.SerializeToElement(request.N ?? 1);
        return (Generation, body);
    }

    private static async Task<Dictionary<string, JsonElement>> VectorizationPayload(OpenAIImageEditRequest request, bool stream, CancellationToken ct)
    {
        var body = CommonPayload(request.Model, request.Size, request.AdditionalProperties, stream);
        if (request.Images?.FirstOrDefault()?.ImageUrl is { Length: > 0 } reference)
            body["image"] = JsonSerializer.SerializeToElement(ImageInput(reference));
        else if (request.ImageFiles?.FirstOrDefault() is { } file)
        {
            await using var input = file.OpenReadStream();
            body["image"] = JsonSerializer.SerializeToElement(new { base64 = await BoundedBase64Async(input, ImageLimit, ct) });
        }
        else throw new ProviderRequestException("QuiverAI vectorization requires an image.");
        return body;
    }

    private static async Task<(string Path, Dictionary<string, JsonElement> Body)> EditPayload(
        OpenAIImageEditRequest request, bool stream, CancellationToken ct)
    {
        if (request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("QuiverAI does not support image masks.");
        var (operation, _) = SplitModel(request.Model);
        if (operation is SvgEdit or SvgAnimate or IconEdit) return await NativeEditPayload(request, operation, stream, ct);
        if (operation == IconGenerate) throw new ProviderRequestException("Use the image generation endpoint for QuiverAI icon generation.", 422);
        var count = (request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0);
        var body = CommonPayload(request.Model, request.Size, request.AdditionalProperties, stream);
        var nativeReferences = body.FirstOrDefault(pair => pair.Key.Equals("references", StringComparison.OrdinalIgnoreCase)).Value;
        var references = new List<JsonElement>();
        var remaining = ImageLimit;
        if (nativeReferences.ValueKind != JsonValueKind.Undefined)
        {
            if (nativeReferences.ValueKind != JsonValueKind.Array)
                throw new ProviderRequestException("QuiverAI references must be an array.");
            foreach (var reference in nativeReferences.EnumerateArray())
            {
                if (Property(reference, "base64") is { ValueKind: JsonValueKind.String } value)
                {
                    var encoded = StripDataUrl(value.GetString()!, ImageLimit);
                    remaining -= Base64Size(encoded);
                    if (remaining < 0) throw new ProviderRequestException("Images exceed the inline size limit.", 413);
                }
                references.Add(reference);
            }
        }
        if (count == 0 && references.Count == 0) throw new ProviderRequestException("QuiverAI image editing requires an image.");
        var routing = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (operation == SvgVectorize || operation is null && UseVectorization(routing, true, request.Prompt))
        {
            if (count != 1 || references.Count != 0)
                throw new ProviderRequestException("QuiverAI vectorization requires exactly one image and does not support references.");
            var vector = await VectorizationPayload(request, stream, ct);
            if (operation is not null) KeepFields(vector, "image", "attributes", "max_output_tokens", "presence_penalty", "temperature", "top_p", "auto_crop", "reasoning_effort", "target_size");
            return (Vectorization, vector);
        }

        if (string.IsNullOrWhiteSpace(request.Prompt))
            throw new ProviderRequestException("QuiverAI generation requires a prompt.");
        foreach (var image in request.Images ?? [])
        {
            if (image.ImageUrl is not { Length: > 0 } reference)
                throw new ProviderRequestException("QuiverAI requires an image URL or base64 image, not a file ID.");
            var input = ImageInput(reference);
            if (input.TryGetValue("base64", out var encoded))
            {
                remaining -= Base64Size(encoded);
                if (remaining < 0) throw new ProviderRequestException("Images exceed the inline size limit.", 413);
            }
            references.Add(JsonSerializer.SerializeToElement(input));
        }
        foreach (var file in request.ImageFiles ?? [])
        {
            await using var input = file.OpenReadStream();
            var encoded = await BoundedBase64Async(input, remaining, ct);
            remaining -= Base64Size(encoded);
            references.Add(JsonSerializer.SerializeToElement(new { base64 = encoded }));
        }
        NativeMediaOptions.Set(body, "references", references);
        NativeMediaOptions.Set(body, "prompt", request.Prompt);
        NativeMediaOptions.Set(body, "n", request.N ?? 1);
        if (operation == SvgGenerate) KeepFields(body, "prompt", "n", "attributes", "max_output_tokens", "presence_penalty", "temperature", "top_p", "instructions", "reasoning_effort", "references");
        return (Generation, body);
    }

    internal static bool UseVectorization(IReadOnlyDictionary<string, JsonElement>? options, bool hasImage, string? prompt)
    {
        if (options?.GetValueOrDefault("endpoint") is { ValueKind: JsonValueKind.String } endpoint)
            return endpoint.GetString()?.TrimStart('/') switch
            {
                "v1/" + Vectorization or Vectorization => true,
                "v1/" + Generation or Generation => false,
                _ => throw new ProviderRequestException("QuiverAI supports only the SVG generation and vectorization endpoints.")
            };
        if (options?.GetValueOrDefault("operation") is { ValueKind: JsonValueKind.String } operation
            && operation.GetString()?.Contains("vector", StringComparison.OrdinalIgnoreCase) == true) return true;
        return hasImage && string.IsNullOrWhiteSpace(prompt);
    }

    internal static Dictionary<string, string> ImageInput(string reference)
    {
        // QuiverAI fetches native URL inputs itself; this gateway does not dereference caller URLs.
        if (Uri.TryCreate(reference, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
            return new() { ["url"] = reference };
        return new() { ["base64"] = StripDataUrl(reference, ImageLimit) };
    }

    private static Dictionary<string, JsonElement> CommonPayload(string model, string? size,
        Dictionary<string, JsonElement>? options, bool stream)
    {
        var body = NativeMediaOptions.Read(Id, options, Reserved);
        foreach (var field in body.Keys.Where(key => key.Equals("allow_styles", StringComparison.OrdinalIgnoreCase)
            || key.Equals("sRef", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            if (body[field].ValueKind != JsonValueKind.Null && !(field.Equals("allow_styles", StringComparison.OrdinalIgnoreCase)
                && body[field].ValueKind == JsonValueKind.False))
                throw new ProviderRequestException("Streaik supports inline QuiverAI styles, not saving or referencing stored styles.");
            body.Remove(field);
        }
        var (_, nativeModel) = SplitModel(model);
        if (string.IsNullOrWhiteSpace(nativeModel)) throw new ProviderRequestException("QuiverAI requires a model ID.");
        body["model"] = JsonSerializer.SerializeToElement(nativeModel);
        body["stream"] = JsonSerializer.SerializeToElement(stream);
        if (size?.Split('x', StringSplitOptions.TrimEntries) is [var w, var h]
            && int.TryParse(w, out var width) && int.TryParse(h, out var height) && width > 0 && height > 0)
            body.TryAdd("attributes", JsonSerializer.SerializeToElement(new { viewBox = new { minX = 0, minY = 0, width, height } }));
        return body;
    }

    private static async Task<string?> SvgBase64Async(JsonElement item, HttpClient delivery, int limit, CancellationToken ct)
    {
        var svg = SvgValue(item);
        if (string.IsNullOrWhiteSpace(svg)) return null;
        if (svg.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return StripDataUrl(svg, limit);
        if (Uri.TryCreate(svg, UriKind.Absolute, out _))
        {
            var asset = await PublicMediaDelivery.DownloadAsync(delivery, svg, "image/svg+xml", limit, ct);
            if (asset.Mime != "image/svg+xml") throw new IOException("QuiverAI did not deliver an SVG asset.");
            return asset.Data;
        }
        if (!svg.Contains("<svg", StringComparison.OrdinalIgnoreCase)) throw new IOException("QuiverAI returned invalid SVG content.");
        if (Encoding.UTF8.GetByteCount(svg) > limit) throw new ProviderRequestException("SVG exceeds the inline size limit.", 413);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));
    }

    private static string? SvgValue(JsonElement item) => item.ValueKind == JsonValueKind.String ? item.GetString()
        : String(item, "svg") ?? String(item, "url") ?? String(Property(item, "data"), "svg") ?? String(Property(item, "data"), "url");

    private static string StripDataUrl(string value, int limit)
    {
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma < 0 || !value[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("QuiverAI requires a base64 data URL.");
            value = value[(comma + 1)..];
        }
        if (Base64Size(value) > limit) throw new ProviderRequestException("Image exceeds the inline size limit.", 413);
        try { if (Convert.FromBase64String(value).Length > 0) return value; }
        catch (FormatException) { }
        throw new ProviderRequestException("QuiverAI requires a valid base64 image.");
    }

    private static int Base64Size(string value) => value.Length / 4 * 3 - (value.EndsWith("==", StringComparison.Ordinal) ? 2 : value.EndsWith('=') ? 1 : 0);
    private static long Created(JsonElement root) => ProviderModelJson.ReadCreated(root) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static OpenAIImageUsage? Usage(JsonElement root)
        => Property(root, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage.Deserialize<OpenAIImageUsage>(Json) : null;
    private static void CheckError(JsonElement root)
    {
        if (Property(root, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new IOException("QuiverAI image request failed.");
    }
}
