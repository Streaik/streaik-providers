using System.Buffers.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MonicaRegistration
{
    public static IServiceCollection AddMonica(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MonicaProvider.Id, "https://openapi.monica.im/v1/");
        PublicMediaDelivery.AddClient(services, MonicaProvider.Assets);
        return services.AddProvider<MonicaProvider>(MonicaProvider.Id);
    }
}

internal sealed class MonicaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageModelRoutingProvider, IImageProvider
{
    internal const string Id = "monica", Assets = "monica-assets";
    private const int ImageLimit = 32 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "stream", "partial_images", "response_format", "n", "files", "images", "mask"
    };

    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(Route(model) is not null);

    internal static bool IsImageTool(string model) => Route(model) is { NativeModel: null };

    private static ImageRoute? Route(string model) => model.ToLowerInvariant() switch
    {
        "flux_pro" or "flux-pro-1.0" => new("gen/flux", "flux_pro", "num_outputs"),
        "flux_dev" or "flux-dev-1.0" => new("gen/flux", "flux_dev", "num_outputs"),
        "flux_schnell" or "flux-schnell-1.0" => new("gen/flux", "flux_schnell", "num_outputs"),
        "sdxl" or "stable-diffusion-xl-1.0" => new("gen/sd", "sdxl", "num_outputs"),
        "sd3" or "stable-diffusion-3-large" => new("gen/sd", "sd3", "num_outputs"),
        "sd3_5" or "stable-diffusion-3.5-large" => new("gen/sd", "sd3_5", "num_outputs"),
        "dall-e-3" => new("gen/dalle", "dall-e-3", "n"),
        "playground-v2-5" or "playground-v2.5" => new("gen/playground", "playground-v2-5", "count"),
        "v_2" or "ideogram-v2" => new("gen/ideogram", "V_2"),
        "upscale" => new("tool/upscale"),
        "removebg" => new("tool/removebg"),
        _ => null
    };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        CheckImageControls(request.PartialImages, request.ResponseFormat);
        var route = RequireRoute(request.Model);
        var body = ImageOptions(request.AdditionalProperties);
        if (route.NativeModel is null) ToolBody(route, body, request.Prompt, null);
        else
        {
            if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("Monica requires an image prompt.");
            NativeMediaOptions.Set(body, "model", route.NativeModel);
            NativeMediaOptions.Set(body, "prompt", request.Prompt);
            if (request.Size is not null) NativeMediaOptions.Set(body, "size", request.Size);
            if (request.N is <= 0) throw new ProviderRequestException("Image count must be positive.");
            if (request.N is { } count && route.CountField is { } field) NativeMediaOptions.Set(body, field, count);
            else if (request.N is > 1) throw new ProviderRequestException("This Monica model generates one image at a time.", 422);
            if (request.Quality is not null) NativeMediaOptions.Set(body, "quality", request.Quality);
            if (request.Style is not null) NativeMediaOptions.Set(body, "style", request.Style);
            if (route.NativeModel == "V_2" && StringValue(body.GetValueOrDefault("aspect_ratio")) is { } aspect && aspect.Contains(':'))
                NativeMediaOptions.Set(body, "aspect_ratio", "ASPECT_" + aspect.Replace(':', '_'));
        }
        return RunImageAsync(route, body, headers, ct);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        CheckImageControls(request.PartialImages, null);
        var route = RequireRoute(request.Model);
        if (route.NativeModel is not null) throw new ProviderRequestException("This Monica model only supports text-to-image generation.", 422);
        if (request.Mask is not null || request.MaskFile is not null || request.ImageFiles is { Length: > 0 }
            || request.Images is { Length: > 1 } || request.Images?.Any(image => image is null || image.FileId is not null) == true)
            throw new ProviderRequestException("Monica image tools accept a single public image URL, not files or masks.", 422);
        var body = ImageOptions(request.AdditionalProperties);
        ToolBody(route, body, request.Prompt, request.Images?.FirstOrDefault()?.ImageUrl);
        return RunImageAsync(route, body, headers, ct);
    }

    private static ImageRoute RequireRoute(string model) => Route(model) ?? throw new ProviderRequestException("Unknown Monica image model.", 422);

    private static void CheckImageControls(int? partialImages, string? format)
    {
        if (partialImages is > 0) throw new ProviderRequestException("Monica does not generate partial images.", 422);
        if (format is not (null or "url" or "b64_json")) throw new ProviderRequestException("Unsupported image response format.");
    }

    private static Dictionary<string, JsonElement> ImageOptions(Dictionary<string, JsonElement>? options)
        => NativeMediaOptions.Read(Id, options, ImageControls, legacyMetadata: true);

    private static string? StringValue(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void ToolBody(ImageRoute route, Dictionary<string, JsonElement> body, string? prompt, string? reference)
    {
        var source = body.TryGetValue("image", out var image) ? StringValue(image) : reference ?? prompt;
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || !uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ProviderRequestException("Monica image tools require a public HTTP(S) image URL.", 422);
        NativeMediaOptions.Set(body, "image", source);
        if (route.Path == "tool/upscale" && !body.ContainsKey("scale")) NativeMediaOptions.Set(body, "scale", 2);
    }

    private async Task<OpenAIImagesResponse> RunImageAsync(ImageRoute route, Dictionary<string, JsonElement> body,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "image/" + route.Path, body, Bearer(key), headers, Json, ct);
        var urls = route.NativeModel is null ? [String(raw, "image")]
            : Array(Property(raw, "data")).Select(item => String(item, "url")).ToArray();
        if (urls.Length is < 1 or > 16 || urls.Any(string.IsNullOrWhiteSpace)) throw new JsonException("Monica returned an invalid image batch.");

        using var assets = CreateClient(Assets);
        var remaining = ImageLimit;
        string? format = null;
        var data = new List<OpenAIImageData>(urls.Length);
        foreach (var url in urls)
        {
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
            {
                ".jpeg" or ".jpg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif",
                ".avif" => "image/avif", ".bmp" => "image/bmp", _ => "image/png"
            };
            var (encoded, mime) = await PublicMediaDelivery.DownloadAsync(assets, url!, fallback, remaining, ct);
            if (!Base64.IsValid(encoded.AsSpan(), out var bytes) || bytes == 0) throw new IOException("Monica returned an empty image.");
            remaining -= bytes;
            var nextFormat = mime switch
            {
                "image/jpg" => "jpeg", "image/x-ms-bmp" => "bmp",
                "image/png" or "image/jpeg" or "image/webp" or "image/gif" or "image/avif" or "image/bmp" => mime[6..],
                _ => throw new IOException("Monica returned an unsupported image format.")
            };
            if (format is not null && format != nextFormat) throw new IOException("Monica returned mixed image formats.");
            format = nextFormat;
            data.Add(new() { B64Json = encoded });
        }

        var safe = NativeMediaOptions.SafeMediaResult(raw, key, urls.OfType<string>());
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = format, Data = data,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, safe), Json) } };
    }

    private sealed record ImageRoute(string Path, string? NativeModel = null, string? CountField = null);
}
