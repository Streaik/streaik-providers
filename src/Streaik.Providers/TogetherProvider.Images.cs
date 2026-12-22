using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class TogetherProvider : IImageProvider, IStreamingImagesProvider
{
    private static readonly HashSet<string> ImageOverrides = new(StringComparer.Ordinal) { "output_format" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: ImageOverrides);
        body.Remove("stream");
        body.Remove("partial_images");
        var explicitUrl = request.Stream != true && string.Equals(request.ResponseFormat, "url", StringComparison.OrdinalIgnoreCase);
        // Together's native Images API documents `base64`/`url` response_format values.
        NativeMediaOptions.Set(body, "response_format", explicitUrl ? "url" : "base64");

        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(
            client, "images/generations", body, Bearer(key), headers, Json, ct);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var result = CompatibleImageGeneration.ReadResult(safe, Id, OutputFormat(body, request), wrapProviderMetadata: true);
        if (!explicitUrl)
        {
            using var delivery = CreateClient(VideoAssets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Together supports text-to-image generation, not image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Together supports text-to-image generation, not image editing.", 422);

    private static string OutputFormat(IReadOnlyDictionary<string, JsonElement> body, OpenAIImageGenerationRequest request)
        => body.GetValueOrDefault("output_format") is { ValueKind: JsonValueKind.String } format && !string.IsNullOrWhiteSpace(format.GetString())
            ? format.GetString()! : request.OutputFormat ?? "jpeg";
}
