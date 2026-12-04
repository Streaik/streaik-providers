using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class EuqaiProviderRegistration
{
    public static IServiceCollection AddEuqai(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EuqaiProvider.Id, "https://api.euqai.eu/v1/");
        PublicMediaDelivery.AddClient(services, EuqaiProvider.Assets);
        return services.AddProvider<EuqaiProvider>(EuqaiProvider.Id);
    }
}

internal sealed class EuqaiProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageProvider, IStreamingImagesProvider
{
    internal const string Id = "euqai";
    internal const string Assets = "euqai-assets";

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, headers, primitive: false, stream: false, ct);

    internal Task<OpenAIImagesResponse> GeneratePrimitiveImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, headers, primitive: true, stream: false, ct);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateAsync(request, headers, primitive: false, stream: true, ct);
        using var delivery = CreateClient(Assets);
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        await foreach (var image in CompatibleImageGeneration.CompleteBatchAsync(Task.FromResult(result), edit: false, ct)) yield return image;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Euqai does not support image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Euqai does not support image editing.", 422);

    private async Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        bool primitive, bool stream, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json);
        foreach (var field in payload.Keys.Where(name => ImageTransportFields.Contains(name)).ToArray()) payload.Remove(field);
        var warnings = new List<object>();
        var size = request.Size;
        if (primitive)
        {
            size = !string.IsNullOrWhiteSpace(size) ? size.Replace(':', 'x')
                : payload.GetValueOrDefault("aspect_ratio") is { ValueKind: JsonValueKind.String } ratio ? AspectSize(ratio.GetString()!) : null;
            if (size is null && payload.ContainsKey("aspect_ratio")) warnings.Add(new { type = "unsupported", feature = "aspectRatio" });
            size ??= "1024x1024";
            NativeMediaOptions.Set(payload, "size", size);
            foreach (var field in payload.Keys.Where(name => PrimitiveControls.Contains(name)).ToArray()) payload.Remove(field);
            if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        }
        if (primitive || stream) NativeMediaOptions.Set(payload, "response_format", "b64_json");
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, CompatiblePath("images/generations"), payload, ChatAuth(), headers, Json, ct);
        var result = primitive ? CompatibleImageGeneration.ReadInlineResult(body, Id, "png")
            : CompatibleImageGeneration.ReadResult(body, Id, request.OutputFormat ?? "png");
        result.Size ??= size;
        result.Quality ??= request.Quality;
        result.Background ??= request.Background;
        if (warnings.Count > 0) (result.AdditionalProperties ??= [])["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        return result;
    }

    private static readonly HashSet<string> ImageTransportFields = new(StringComparer.OrdinalIgnoreCase)
        { "stream", "partial_images", "files", "image", "images", "image[]", "mask", "mask[]", "providerMetadata", "providerOptions" };
    private static readonly HashSet<string> PrimitiveControls = new(StringComparer.OrdinalIgnoreCase) { "n", "seed", "aspect_ratio" };

    // Keep the AI Happy SDK sizing range; explicit sizes go through unchanged apart from the separator.
    private static string? AspectSize(string value)
    {
        if (value.Split(':') is not [var w, var h] || !double.TryParse(w, CultureInfo.InvariantCulture, out var width)
            || !double.TryParse(h, CultureInfo.InvariantCulture, out var height) || width <= 0 || height <= 0) return null;
        var ratio = width / height;
        var scaledHeight = Math.Round(1920 / ratio);
        if (scaledHeight is >= 1024 and <= 1080) return $"1920x{(int)scaledHeight}";
        var scaledWidth = Math.Round(1080 * ratio);
        return scaledWidth is >= 1024 and <= 1920 ? $"{(int)scaledWidth}x1080" : null;
    }
}
