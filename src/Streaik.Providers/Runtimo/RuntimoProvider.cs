using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Runtimo;

public static class RuntimoRegistration
{
    public static IServiceCollection AddRuntimo(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RuntimoProvider.Id, "https://alpha.rest.runtimo.com/");
        PublicMediaDelivery.AddClient(services, RuntimoProvider.Assets);
        services.TryAddSingleton(sp => new RuntimoVideoStore(sp.GetService<TimeProvider>() ?? TimeProvider.System));
        return services.AddProvider<RuntimoProvider>(RuntimoProvider.Id);
    }
}

internal sealed class RuntimoProvider(IHttpClientFactory clients, IProviderCredentials credentials, RuntimoVideoStore videos)
    : IModelListingProvider, IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "runtimo";
    internal const string Assets = Id + "-assets";
    private const int MediaLimit = 24 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "prompt", "stream", "partial_images", "response_format", "image", "images", "mask", "seed", "aspect_ratio" };
    private static readonly HashSet<string> InputControls = new(StringComparer.OrdinalIgnoreCase) { "prompt" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var root = await NativeHttp.GetAsync<JsonElement>(client, "v1/models?limit=10000", h => h.Authorization = new("Bearer", key), ct);
        var models = Property(root, "models");
        if (models.ValueKind != JsonValueKind.Array) throw new JsonException("Runtimo model discovery is missing its models array.");
        foreach (var row in Array(models))
        {
            if (String(row, "endpoint_id") is not { } model || !ValidModel(model)) continue;
            var metadata = Property(row, "metadata");
            var category = String(metadata, "category");
            var type = category?.EndsWith("to-image", StringComparison.OrdinalIgnoreCase) == true ? "image"
                : category?.EndsWith("to-video", StringComparison.OrdinalIgnoreCase) == true ? "video" : null;
            if (type is not null) yield return new() { Id = model, Name = String(metadata, "display_name") ?? model,
                Description = String(metadata, "description"), OwnedBy = Id, Type = type };
        }
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, null, Read(Id, request.AdditionalProperties, Controls),
            ImageWarnings(request.AdditionalProperties, request.Size, request.N), headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var warnings = ImageWarnings(request.AdditionalProperties, request.Size, request.N);
        var count = (request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0);
        if (count > 1) warnings.Add(new { type = "unsupported", feature = "files.additional" });
        if (request.Mask is not null || request.MaskFile is not null) warnings.Add(new { type = "unsupported", feature = "mask" });
        string? reference = null;
        if (request.Images?.FirstOrDefault() is { } image)
            reference = Reference(image.ImageUrl ?? throw new ProviderRequestException("Runtimo requires an image URL or inline reference, not a file ID.", 422), "image/png");
        else if (request.ImageFiles?.FirstOrDefault() is { } file)
        {
            if (file.ContentType is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif"))
                throw new ProviderRequestException("Runtimo requires an image upload.", 415);
            await using var stream = file.OpenReadStream();
            reference = $"data:{file.ContentType};base64,{await BoundedBase64Async(stream, MediaLimit, ct)}";
        }
        return await ImageAsync(request.Model, request.Prompt, reference, Read(Id, request.AdditionalProperties, Controls), warnings, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? reference, Dictionary<string, JsonElement> payload,
        List<object> warnings, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var (body, path, _) = await InvokeAsync(model, prompt, reference, payload, key, headers, ct);
        var (outputs, native) = await ReadOutputsAsync(body, path, "image", key, ct);
        var result = new OpenAIImagesResponse { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = outputs[0].Mime[6..],
            Data = outputs.Select(item => new OpenAIImageData { B64Json = item.Data }).ToList(),
            AdditionalProperties = NativeTextTask.Metadata(Id, native) };
        if (warnings.Count != 0) result.AdditionalProperties["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        return result;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data!) yield return CompletedImage(result, edit: false, image.B64Json!);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var image in result.Data!) yield return CompletedImage(result, edit: true, image.B64Json!);
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var input = request.Image is { Data: { Length: > 0 } source } image ? Reference(source, image.MediaType ?? "image/png") : null;
        List<object> warnings = [];
        if (request.Resolution is not null) warnings.Add(Unsupported("resolution"));
        if (request.AspectRatio is not null) warnings.Add(Unsupported("aspectRatio"));
        if (request.Duration is not null) warnings.Add(Unsupported("duration"));
        if (request.Seed is not null) warnings.Add(Unsupported("seed"));
        if (request.Fps is not null) warnings.Add(Unsupported("fps"));
        if (request.N is not null) warnings.Add(Unsupported("n"));
        if (request.InputReferences?.Any() == true || request.FrameImages?.Any() == true) warnings.Add(Unsupported("additional media references"));
        var (body, path, upstream) = await InvokeAsync(request.Model, request.Prompt, input, ReadScoped(Id, request.ProviderOptions, Controls), key, headers, ct);
        var (outputs, native) = await ReadOutputsAsync(body, path, "video", key, ct);
        ct.ThrowIfCancellationRequested();
        var response = new HeaderResponseData { ModelId = request.Model, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!) };
        var result = new RuntimoVideoStore.Completed(outputs, native, warnings, response);
        return new() { Operation = videos.Save(key, result), Warnings = warnings, ProviderMetadata = new() { [Id] = native },
            Response = new() { ModelId = response.ModelId, Timestamp = response.Timestamp, Headers = response.Headers } };
    }

    public Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = videos.Read(operation, RequiredKey(credentials, Id));
        return Task.FromResult<VideoOperationStatusResult>(new VideoOperationCompletedResult
        {
            Videos = result.Media.Select(item => new VideoOperationVideoData { Type = "base64", Data = item.Data, MediaType = item.Mime }).ToArray(),
            Warnings = result.Warnings, ProviderMetadata = new() { [Id] = result.Native },
            Response = new() { ModelId = result.Response.ModelId, Timestamp = result.Response.Timestamp, Headers = result.Response.Headers }
        });
    }

    private async Task<(JsonElement Body, string Path, Dictionary<string, string?> Headers)> InvokeAsync(string model, string prompt, string? reference,
        Dictionary<string, JsonElement> payload, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidModel(model)) throw new ProviderRequestException("Invalid Runtimo endpoint ID.");
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Runtimo requires a prompt.");
        var input = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in payload.ToArray())
        {
            if (!name.Equals("input", StringComparison.OrdinalIgnoreCase)) continue;
            payload.Remove(name);
            if (value.ValueKind is JsonValueKind.Null) continue;
            if (value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Runtimo input must be an object.");
            foreach (var (field, option) in Read(Id, value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value), InputControls)) input[field] = option;
        }
        Set(input, "prompt", prompt);
        if (reference is not null) Set(input, "image_url", reference);
        Set(payload, "input", input);
        var path = $"v1/models/{string.Join('/', model.Split('/').Select(Uri.EscapeDataString))}/call";
        using var client = clients.CreateClient(Id);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, path, payload, h => h.Authorization = new("Bearer", key), headers, Json, ct);
        return (body, path, upstream);
    }

    private async Task<(RuntimoVideoStore.Media[] Outputs, JsonElement Native)> ReadOutputsAsync(JsonElement body, string path, string kind, string key, CancellationToken ct)
    {
        var video = kind == "video";
        var entries = Array(Field(body, kind + "s")).Select(item => Output(item, kind)).OfType<OutputAsset>().Take(11).ToArray();
        if (entries.Length == 0 && Output(Field(body, kind), kind) is { } single) entries = [single];
        if (entries.Length == 0 && video && Output(body, kind) is { } root) entries = [root];
        if (entries.Length is 0 or > 10) throw new JsonException($"Runtimo returned an invalid number of {kind} outputs.");

        using var delivery = clients.CreateClient(Assets);
        var remaining = MediaLimit;
        var outputs = new List<RuntimoVideoStore.Media>();
        foreach (var asset in entries)
        {
            var fallback = asset.Mime ?? (video ? "video/mp4" : "image/png");
            var value = asset.Value;
            string data, mime;
            if (Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
                (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, value, fallback, remaining, ct);
            else (data, mime) = Inline(value, fallback, remaining);
            if (!mime.StartsWith(kind + "/", StringComparison.OrdinalIgnoreCase)) throw new JsonException("Unexpected Runtimo output media type.");
            if ((remaining -= DecodedSize(data)) < 0) throw new ProviderRequestException("Runtimo output exceeds the inline size limit.", 413);
            outputs.Add(new(data, mime));
        }
        var safe = SafeMediaResult(AgentWireMetadata.Safe(body), key, entries.Select(entry => entry.Value));
        return (outputs.ToArray(), JsonSerializer.SerializeToElement(new { endpoint = path, body = safe }, Json));
    }

    private sealed record OutputAsset(string Value, string? Mime = null);
    private static OutputAsset? Output(JsonElement item, string kind, int depth = 0)
    {
        if (item.ValueKind == JsonValueKind.String) return item.GetString() is { Length: > 0 } text ? new(text) : null;
        if (item.ValueKind != JsonValueKind.Object) return null;
        var mime = Text(item, "content_type", "media_type", "mime_type", "mimeType");
        var value = Text(item, "url", kind + "_url", kind + "Url", "output_url", "outputUrl", "download_url", "downloadUrl",
            "file_url", "fileUrl", "b64_json", "base64", "data");
        return value is not null ? new(value, mime) : depth < 4 ? Output(Field(item, kind), kind, depth + 1) : null;
    }

    private static string? Text(JsonElement item, params string[] names)
        => names.Select(name => Field(item, name)).FirstOrDefault(value => value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
            is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
    private static JsonElement Field(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object
        ? item.EnumerateObject().FirstOrDefault(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value : default;

    private static string Reference(string value, string mime)
    {
        if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return PublicMediaDelivery.RequirePublicHttpsUri(value).AbsoluteUri;
        var (data, type) = Inline(value, mime, MediaLimit);
        if (!type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("Runtimo requires an image reference.");
        return $"data:{type};base64,{data}";
    }

    private static (string Data, string Mime) Inline(string data, string mime, int limit)
    {
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = data.IndexOf(',');
            if (comma < 13 || !data.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new JsonException("Invalid Runtimo media data URL.");
            mime = data[5..(comma - 7)];
            data = data[(comma + 1)..];
        }
        if (data.Length > ((limit + 2) / 3) * 4 || DecodedSize(data) > limit)
            throw new ProviderRequestException("Runtimo media exceeds the inline size limit.", 413);
        if (!System.Buffers.Text.Base64.IsValid(data) || data.Length == 0) throw new JsonException("Invalid Runtimo base64 media.");
        return (data, mime);
    }

    private static int DecodedSize(string data) => data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
    private static bool ValidModel(string model) => model is { Length: > 0 and <= 512 }
        && model.Split('/').All(segment => segment.Length > 0 && segment is not ("." or "..")
            && segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '@' or ':' or '+'));
    private static object Unsupported(string feature) => new { type = "unsupported", feature, details = "Pass model-specific settings through providerOptions.runtimo.input." };
    private static List<object> ImageWarnings(Dictionary<string, JsonElement>? options, string? size, int? count)
    {
        List<object> warnings = [];
        if (size is not null) warnings.Add(Unsupported("size"));
        if (count is not null) warnings.Add(Unsupported("n"));
        if (options?.ContainsKey("seed") == true) warnings.Add(Unsupported("seed"));
        if (options?.ContainsKey("aspect_ratio") == true) warnings.Add(Unsupported("aspectRatio"));
        return warnings;
    }
}
