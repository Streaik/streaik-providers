using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.HorayAI;

public static class HorayAIProviderRegistration
{
    public static IServiceCollection AddHorayAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HorayAIProvider.Id, "https://api.horay.ai/v1/");
        PublicMediaDelivery.AddClient(services, HorayAIProvider.Assets);
        return services.AddProvider<HorayAIProvider>(HorayAIProvider.Id);
    }
}

internal sealed class HorayAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "horayai";
    internal const string Assets = "horayai-assets";
    private const string Flux = "black-forest-labs/FLUX.1-schnell";
    private const string DefaultSize = "1024x1024";
    private const int InlineLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> Sizes = [DefaultSize, "1536x1536", "768x512", "768x1024", "1024x576", "576x1024"];
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "size", "n", "stream", "partial_images", "response_format", "aspect_ratio", "aspectRatio",
        "mask", "files", "image", "images", "input"
    };

    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var raw = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(raw, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model || Property(item, "active").ValueKind == JsonValueKind.False || !seen.Add(model)) continue;
            yield return new()
            {
                Id = model, Name = String(item, "name") ?? (model == Flux ? "FLUX.1-schnell" : model),
                Type = model == Flux ? "image" : String(item, "type") ?? "language", OwnedBy = String(item, "owned_by") ?? Id,
                Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description"),
                ContextWindow = ProviderModelJson.ReadInt32(item, "context_length"), MaxTokens = ProviderModelJson.ReadInt32(item, "max_output_tokens")
            };
        }
        if (!seen.Contains(Flux)) yield return new() { Id = Flux, Name = "FLUX.1-schnell", Type = "image", OwnedBy = Id };
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        if (model == Flux) return true;
        await foreach (var entry in ListModelsAsync(ct))
            if (entry.Id == model) return entry.Type == "image";
        return false;
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, headers, returnUrls: request.ResponseFormat == "url", ct);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateAsync(request, headers, returnUrls: false, ct);
        foreach (var image in result.Data!)
        {
            ct.ThrowIfCancellationRequested();
            yield return NativeMediaOptions.CompletedImage(result, edit: false, image.B64Json!);
        }
    }

    private async Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        bool returnUrls, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("HorayAI requires an image prompt.");
        var key = ApiKey();
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        var warnings = new List<object>();
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.AdditionalProperties?.ContainsKey("aspect_ratio") == true)
            warnings.Add(new { type = "unsupported", feature = "aspectRatio" });
        var size = request.Size?.Trim();
        if (!string.IsNullOrWhiteSpace(size) && !Sizes.Contains(size))
        {
            warnings.Add(new { type = "unsupported", feature = "size", details = $"Unsupported size '{size}', using {DefaultSize}." });
            size = DefaultSize;
        }
        if (!string.IsNullOrEmpty(size) || !payload.Keys.Any(name => name.Equals("image_size", StringComparison.OrdinalIgnoreCase)))
            NativeMediaOptions.Set(payload, "image_size", string.IsNullOrEmpty(size) ? DefaultSize : size);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);

        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "image/generations", payload, Bearer(key), headers, Json, ct);
        var urls = Array(Property(raw, "images")).Select(image => String(image, "url"))
            .OfType<string>().Where(url => !string.IsNullOrWhiteSpace(url)).ToArray();
        if (urls.Length == 0) throw new JsonException("HorayAI did not return any usable images.");

        using var delivery = returnUrls ? null : CreateClient(Assets);
        var data = new List<OpenAIImageData>();
        var remaining = InlineLimit;
        string? format = null;
        foreach (var url in urls)
        {
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            if (url.Contains(key, StringComparison.Ordinal)) throw new IOException("HorayAI returned an image URL containing credentials.");
            var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "jpeg", ".webp" => "webp", _ => "png"
            };
            if (delivery is null)
            {
#pragma warning disable CS0618 // The caller explicitly requested legacy URL output.
                data.Add(new() { Url = url });
#pragma warning restore CS0618
                format ??= fallback;
                continue;
            }
            var (encoded, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "image/" + fallback, remaining, ct);
            if (encoded.Length == 0) throw new IOException("HorayAI returned an empty image.");
            remaining -= encoded.Length / 4 * 3 - (encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0);
            data.Add(new() { B64Json = encoded });
            format ??= mime == "image/svg+xml" ? "svg" : mime[6..];
        }

        var metadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(raw, key, urls));
        return new()
        {
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = data, OutputFormat = format,
            AdditionalProperties = new()
            {
                ["providerMetadata"] = JsonSerializer.SerializeToElement(metadata, Json),
                ["warnings"] = JsonSerializer.SerializeToElement(warnings, Json)
            }
        };
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("HorayAI supports text-to-image generation only.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("HorayAI supports text-to-image generation only.", 422);
}
