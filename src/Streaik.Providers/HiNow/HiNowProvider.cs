using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.HiNow;

public static class HiNowRegistration
{
    public static IServiceCollection AddHiNow(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HiNowProvider.Id, "https://api.hinow.ai/v1/");
        PublicMediaDelivery.AddClient(services, HiNowProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<HiNowProvider>(HiNowProvider.Id);
    }
}

internal sealed partial class HiNowProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IImageProvider, IStreamingImagesProvider, IVideoProvider,
      ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "hinow";
    internal const string Assets = Id + "-assets";
    public bool UsesScopedChatOptions => true;

    protected override Dictionary<string, JsonElement> ChatPayload(Streaik.ChatCompletions.Models.ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        var partition = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return await cache.GetOrCreateAsync((Id, "models", partition), async entry =>
        {
            using var client = CreateClient();
            var result = await NativeHttp.GetAsync<JsonElement>(client, "models", Bearer(key), ct);
            if (Property(result, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing HiNow model catalog.");
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            return result;
        });
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        try
        {
            await foreach (var entry in ListModelsAsync(ct))
                if (entry.Id == model) return entry.Type;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or ProviderRequestException or OperationCanceledException)
        {
            // Catalog access is not a prerequisite for native text requests against a known model ID.
        }
        return null;
    }

    protected override string ReadModelType(JsonElement row)
        => ModelType(String(row, "type")) ?? ModelType(String(row, "endpoint")) ?? "language";

    private static string? ModelType(string? type) => type?.Trim().TrimEnd('/').ToLowerInvariant() switch
    {
        "chat" or "chat/completions" or "llm" or "text" or "language" or "text-generation" => "language",
        "embedding" or "embeddings" => "embedding",
        "image" or "images" or "image-generation" => "image",
        "video" or "videos" or "video-generation" => "video",
        "speech" or "tts" or "audio/speech" or "text-to-speech" => "speech",
        "transcription" or "transcriptions" or "stt" or "asr" or "audio/transcriptions" or "speech-to-text" => "transcription",
        { } path when path.StartsWith("/v1/", StringComparison.Ordinal) => ModelType(path[4..]),
        { } path when path.StartsWith("v1/", StringComparison.Ordinal) => ModelType(path[3..]),
        _ => null
    };

    protected override int? ReadMaxTokens(JsonElement row)
        => Property(row, "max_output_tokens") is { ValueKind: JsonValueKind.Number } max && max.TryGetInt32(out var value)
            ? value : base.ReadMaxTokens(row);

    protected override ModelPricing? Pricing(JsonElement row)
    {
        var cost = Property(row, "cost");
        var pricing = ProviderPrices.ReadPair(cost, "input", "output");
        if (pricing is not null && String(cost, "type") == "mtoken")
        {
            pricing.Input /= 1_000_000m;
            pricing.Output /= 1_000_000m;
        }
        return pricing;
    }
}
