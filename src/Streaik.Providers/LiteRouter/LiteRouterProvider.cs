using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LiteRouterProviderRegistration
{
    public static IServiceCollection AddLiteRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LiteRouterProvider.Id, "https://api.literouter.com/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, LiteRouterProvider.Images, "https://image.literouter.com/");
        return services.AddProvider<LiteRouterProvider>(LiteRouterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class LiteRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true), IImageProvider, IStreamingImagesProvider
{
    internal const string Id = "literouter", Images = "literouter-images";
    private const int ImageLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "size", "n", "response_format", "output_format", "partial_images", "image", "images", "files", "mask" };

    protected override bool AcceptChatOptionEnvelopes => true;

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("LiteRouter requires a prompt.");
        var key = ApiKey();
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "prompt", request.Prompt);
        if (request.Size is { Length: > 0 } size && !size.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            var parts = size.Split(['x', 'X']);
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width) || width <= 0
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var height) || height <= 0)
                throw new ProviderRequestException("LiteRouter image size must be WIDTHxHEIGHT.");
            NativeMediaOptions.Set(body, "width", width);
            NativeMediaOptions.Set(body, "height", height);
        }

        using var client = CreateClient(Images);
        using var response = await SendAsync(client, HttpMethod.Post, "generate", JsonContent.Create(body, options: Json), "Bearer", key, headers, ct);
        if (response.Content.Headers.ContentLength > ImageLimit) throw new ProviderRequestException("LiteRouter image exceeds the inline size limit.", 413);
        var mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        if (mime is not (null or "image/jpeg" or "application/octet-stream")) throw new JsonException("LiteRouter did not return a JPEG image.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var image = await BoundedBase64Async(stream, ImageLimit, ct);
        var result = new OpenAIImagesResponse
        {
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = [new() { B64Json = image }], OutputFormat = "jpeg", Size = request.Size,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id,
                NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(new { headers = NativeHttp.SafeResponseMetadataHeaders(response) }, Json), key)), Json) }
        };
        if (request.N is > 1) result.AdditionalProperties["warnings"] = JsonSerializer.SerializeToElement(new[] { new { type = "unsupported", feature = "n" } }, Json);
        return result;
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("LiteRouter supports text-to-image generation only.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("LiteRouter supports text-to-image generation only.", 422);
}
