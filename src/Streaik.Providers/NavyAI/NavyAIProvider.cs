using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NavyAIRegistration
{
    public static IServiceCollection AddNavyAI(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, NavyAIProvider.Id, "https://api.navy/v1/");
        PublicMediaDelivery.AddClient(services, NavyAIProvider.Assets);
        return services.AddProvider<NavyAIProvider>(NavyAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class NavyAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleNativeGatewayText(clients, credentials, Id, preserveBatchTranscriptDetails: true), IImageModelRoutingProvider,
      IStreamingImagesProvider, IVideoProvider, IStreamingSpeechEventsProvider, IStreamingTranscriptionProvider
{
    internal const string Id = "navyai", Assets = "navyai-assets";
    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        // The upstream model catalog is public; do not make a shared cache credential-dependent.
        const string cacheKey = "navyai-public-models";
        if (cache.TryGetValue<JsonElement>(cacheKey, out var cached)) return cached;
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        if (catalog.ValueKind == JsonValueKind.Array || Property(catalog, "data").ValueKind == JsonValueKind.Array)
            cache.Set(cacheKey, catalog, TimeSpan.FromMinutes(5));
        return catalog;
    }

    protected override string ReadModelType(JsonElement row)
        => (String(row, "type") ?? String(row, "model_type"))?.ToLowerInvariant() switch
        {
            "tts" or "text_to_speech" or "text-to-speech" or "speech" => "speech",
            "stt" or "asr" or "speech_to_text" or "speech-to-text" or "transcription" => "transcription",
            "image_generation" or "text_to_image" or "text-to-image" or "image" => "image",
            "video_generation" or "text_to_video" or "text-to-video" or "video" => "video",
            "embedding" or "embeddings" => "embedding",
            "chat" or "text" or "language" => "language",
            _ => ModelType(String(row, "id") ?? "")
        };

    private static string ModelType(string model)
    {
        var id = model.ToLowerInvariant();
        if (id.Contains("veo") || id.Contains("sora") || id.Contains("video")) return "video";
        if (id.Contains("flux") || id.Contains("dall-e") || id.Contains("gpt-image") || id.Contains("imagen")) return "image";
        if (id.Contains("whisper") || id.Contains("transcribe") || id.Contains("scribe")) return "transcription";
        if (id.Contains("tts") || id.Contains("eleven")) return "speech";
        return id.Contains("embed") ? "embedding" : "language";
    }

    internal async Task<string?> ResolveMediaTypeAsync(string model, CancellationToken ct)
    {
        try
        {
            await foreach (var item in ListModelsAsync(ct))
                if (item.Id.Equals(model, StringComparison.Ordinal)) return MediaType(item.Type);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            // Catalog access is independent of inference; fall back to the legacy model naming rules.
        }
        return MediaType(ModelType(model));

        static string? MediaType(string? type) => type is "video" or "image" or "speech" or "transcription" ? type : null;
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => await ResolveMediaTypeAsync(model, ct) == "image";
    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());
}
