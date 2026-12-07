using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class GetimgRegistration
{
    public static IServiceCollection AddGetimg(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GetimgProvider.Id, "https://api.getimg.ai/v2/");
        PublicMediaDelivery.AddClient(services, GetimgProvider.Assets);
        return services.AddProvider<GetimgProvider>(GetimgProvider.Id);
    }
}

internal sealed partial class GetimgProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "getimg";
    internal const string Assets = "getimg-assets";
    private const int ImageLimit = 32 * 1024 * 1024;
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "partial_images", "n", "size", "mask", "image", "files", "response_format", "provider_options" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        using var client = clients.CreateClient(Id);
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", Auth(), ct);
        foreach (var item in Array(body.ValueKind == JsonValueKind.Array ? body : Property(body, "data")))
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "id") is not { Length: > 0 } model) continue;
            var tags = new List<string>();
            if (Property(item, "supported_references") is { ValueKind: JsonValueKind.Object } references)
                tags.AddRange(references.EnumerateObject().Select(field => field.Name));
            if (Property(item, "supports_sound").ValueKind == JsonValueKind.True) tags.Add("audio");
            yield return new() { Id = model, Name = String(item, "name") ?? model, OwnedBy = String(item, "provider") ?? String(item, "owned_by") ?? Id,
                Description = String(item, "description"), Type = String(item, "type")?.ToLowerInvariant() ?? (model.Contains("video", StringComparison.OrdinalIgnoreCase) ? "video" : "image"),
                Created = DateTimeOffset.TryParse(String(item, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var created)
                    ? created.ToUnixTimeSeconds() : ProviderModelJson.ReadCreated(item),
                Tags = tags.Count == 0 ? null : tags.Distinct(StringComparer.Ordinal).ToList() };
        }
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.N, request.Size, request.OutputFormat, false, [], request.AdditionalProperties, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var images = new List<string>();
        foreach (var input in request.Images ?? []) images.Add(input.ImageUrl ?? throw new ProviderRequestException("Getimg requires image URLs or inline image data, not a file ID."));
        foreach (var file in request.ImageFiles ?? []) images.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
        return await ImageAsync(request.Model, request.Prompt, request.N, request.Size, request.OutputFormat, request.Mask is not null || request.MaskFile is not null,
            images, request.AdditionalProperties, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var item in result.Data ?? []) yield return NativeMediaOptions.CompletedImage(WithSingleImage(result, item), false);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var item in result.Data ?? []) yield return NativeMediaOptions.CompletedImage(WithSingleImage(result, item), true);
    }

    private static OpenAIImagesResponse WithSingleImage(OpenAIImagesResponse source, OpenAIImageData item)
        => new() { Data = [item], Created = source.Created, OutputFormat = source.OutputFormat,
            Usage = source.Usage, AdditionalProperties = source.AdditionalProperties };

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string? prompt, int? n, string? size, string? format, bool mask,
        IReadOnlyList<string> inputs, Dictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = BuildPayload(model, prompt, NativeMediaOptions.Read(Id, options, ImageControls));
        var warnings = new List<object>();
        if (size is not (null or "auto")) warnings.Add(Unsupported("size"));
        if (n is > 1) warnings.Add(Unsupported("n"));
        if (mask) warnings.Add(Unsupported("mask"));
        if (format is not null && !fields.ContainsKey("output_format")) NativeMediaOptions.Set(fields, "output_format", format);
        AddReferences(fields, inputs.Select(url => new { url }).ToArray(), warnings);
        using var client = clients.CreateClient(Id);
        var (body, _) = await NativeHttp.PostJsonAsync(client, "images/generations", fields, Auth(), headers, Json, ct);
        if (Failed(body)) throw new IOException(Error(body));
        var images = new List<OpenAIImageData>();
        var outputFormat = format;
        foreach (var output in Outputs(body))
        {
            var mime = OutputMime(output, "image/jpeg");
            var data = String(output, "b64_json");
            if (string.IsNullOrWhiteSpace(data) && String(output, "url") is { Length: > 0 } url)
                (data, mime) = await AssetAsync(client, url, mime, ImageLimit, ct);
            if (string.IsNullOrWhiteSpace(data)) continue;
            if (data.Length > 4L * ((ImageLimit + 2) / 3)) throw new IOException("Getimg image output exceeds the inline size limit.");
            outputFormat = mime == "image/svg+xml" ? "svg" : mime[6..];
            images.Add(new() { B64Json = data });
        }
        if (images.Count == 0) throw new JsonException("Getimg returned no images.");
        return new OpenAIImagesResponse { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = images, OutputFormat = outputFormat,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(body), Json),
                ["warnings"] = JsonSerializer.SerializeToElement(warnings, Json) } };
    }

    private static Dictionary<string, JsonElement> BuildPayload(string model, string? prompt, Dictionary<string, JsonElement> fields)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Getimg requires a prompt.");
        NativeMediaOptions.Set(fields, "model", model);
        NativeMediaOptions.Set(fields, "prompt", prompt);
        if (fields.Remove("aspectRatio", out var ratio)) fields.TryAdd("aspect_ratio", ratio);
        return fields;
    }

    private static void AddReferences<T>(Dictionary<string, JsonElement> payload, T[] references, List<object> warnings)
    {
        if (references.Length == 0) return;
        if (payload.ContainsKey("images")) warnings.Add(new { type = "other", message = "Getimg native images override the request's image references." });
        else NativeMediaOptions.Set(payload, "images", references);
    }

    private async Task<(string Data, string Mime)> AssetAsync(HttpClient api, string url, string mime, int limit, CancellationToken ct)
    {
        var target = PublicMediaDelivery.RequirePublicHttpsUri(url);
        if (!target.IdnHost.Equals("api.getimg.ai", StringComparison.OrdinalIgnoreCase))
        {
            using var delivery = clients.CreateClient(Assets);
            return await PublicMediaDelivery.DownloadAsync(delivery, url, mime, limit, ct);
        }
        using var outgoing = new HttpRequestMessage(HttpMethod.Get, target);
        Auth()(outgoing.Headers);
        using var response = await NativeHttp.SendAsync(api, outgoing, ct);
        if (response.Content.Headers.ContentLength > limit) throw new IOException("Getimg media output exceeds the inline size limit.");
        if (response.Content.Headers.ContentType?.MediaType is { } type && type != "application/octet-stream")
        {
            if (!type.StartsWith(mime[..(mime.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected Getimg asset type.");
            mime = type.ToLowerInvariant();
        }
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return (await BoundedBase64Async(stream, limit, ct), mime);
    }

    private static string OutputMime(JsonElement item, string fallback)
        => String(item, "mime_type") is { } mime && MediaTypeHeaderValue.TryParse(mime, out var parsed)
            && parsed.MediaType is { } type && type.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase)
            ? type.ToLowerInvariant() : fallback;

    private Action<HttpRequestHeaders> Auth() => headers => headers.Authorization = new("Bearer", RequiredKey(credentials, Id));
    private static IEnumerable<JsonElement> Outputs(JsonElement body) => Array(Property(body, "data"));
    private static string? Status(JsonElement body) => String(body, "status")?.ToLowerInvariant();
    private static bool Failed(JsonElement body) => Status(body) is "failed" or "error" or "canceled" or "cancelled";
    private static string Error(JsonElement body) => String(body, "error") ?? String(Property(body, "error"), "message") ?? "Getimg generation failed.";
    private static object Unsupported(string feature) => new { type = "unsupported", feature };

    private Dictionary<string, JsonElement> Metadata(JsonElement body)
    {
        var key = RequiredKey(credentials, Id);
        var safe = NativeMediaOptions.SafeResult(body, key);
        foreach (var item in Outputs(body))
            if (String(item, "url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Query.Length > 0 || uri.Fragment.Length > 0))
                safe = NativeMediaOptions.SafeResult(safe, key, url);
        return new() { [Id] = safe };
    }

}
