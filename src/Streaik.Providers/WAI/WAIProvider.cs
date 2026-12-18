using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class WAIProviderRegistration
{
    public static IServiceCollection AddWAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WAIProvider.Id, "https://api.w.ai/v1/");
        PublicMediaDelivery.AddClient(services, WAIProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<WAIProvider>(WAIProvider.Id);
    }
}

internal sealed partial class WAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "wai";
    internal const string Assets = Id + "-assets";
    private readonly BearerTextEndpoints _responses = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override bool HasPublicCatalog => true;

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.StreamResponseAsync(request, headers, ct);

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        var cacheKey = (Id, "models", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        if (cache.TryGetValue(cacheKey, out JsonElement cached)) return cached;
        using var client = CreateClient();
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), ct);
        if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException("WAI model discovery requires a data array.");
        return cache.Set(cacheKey, body, TimeSpan.FromMinutes(15));
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var body = await FetchModelsAsync(ConfiguredApiKey() ?? "", ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(body, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } id || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            var type = ModelType(row, id);
            if (type is null || !seen.Add(id)) continue;
            var nativePrice = Property(row, "pricing");
            var pricing = ProviderPrices.ReadPair(nativePrice, "prompt", "completion");
            if (pricing is not null)
            {
                pricing.InputCacheRead = ProviderPrices.TokenPrice(Property(nativePrice, "input_cache_reads"));
                pricing.InputCacheWrite = ProviderPrices.TokenPrice(Property(nativePrice, "input_cache_writes"));
            }
            yield return new() { Id = id, Type = type, Name = String(row, "name") ?? id, OwnedBy = String(row, "owned_by") ?? Id,
                Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row), Pricing = pricing,
                ContextWindow = Int(row, "context_length") ?? Int(row, "context_window"),
                MaxTokens = Int(row, "max_output_length") ?? Int(row, "max_tokens") };
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        if (!string.IsNullOrWhiteSpace(key))
        {
            try
            {
                var body = await FetchModelsAsync(key, ct);
                foreach (var row in Array(Property(body, "data")))
                    if (String(row, "id") == model && Property(row, "active").ValueKind != JsonValueKind.False)
                        return ModelType(row, model) == "image";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException)
            {
                // A discovery failure should not prevent inference.
            }
        }
        return ModelType(default, model) == "image";
    }

    private static int? Int(JsonElement row, string property) => Property(row, property) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var value) ? value : null;

    private static string? ModelType(JsonElement row, string id)
    {
        var name = id[(id.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return String(row, "type")?.Trim().ToLowerInvariant() switch
        {
            "image" or "image-generation" or "image-edit" => "image",
            "language" or "chat" or "text" or "llm" => "language",
            null or "" or "model" => name switch
            {
                "mmaudio" => null,
                _ when name.Contains("video") || name.Contains("i2v") || name.Contains("t2v") || name.StartsWith("wan-")
                    || name.StartsWith("wan2") || name.StartsWith("wan3") || name.StartsWith("veo-")
                    || name.Contains("seedance") || name.Contains("whisper") || name.Contains("transcribe") || name.Contains("rerank")
                    || name.Contains("embed") || name.Contains("tts") || name.Contains("realtime") => null,
                _ when name.Contains("image") || name.Contains("flux") || name.Contains("stable-diffusion") || name.Contains("sdxl")
                    || name.Contains("sd3.5") || name.Contains("dall-e") || name.Contains("dalle") || name.Contains("imagen")
                    || name.Contains("ideogram") || name.Contains("riverflow") || name.Contains("kandinsky") || name.Contains("dreamshaper")
                    || name.Contains("bria") || name.Contains("seedream") || name.Contains("recraft") || name.Contains("hidream")
                    || name.Contains("upscale") => "image",
                _ => "language"
            },
            _ => null
        };
    }
}
