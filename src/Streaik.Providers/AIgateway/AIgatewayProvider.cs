using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AIgatewayRegistration
{
    public static IServiceCollection AddAIgateway(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, AIgatewayProvider.Id, "https://api.aigateway.sh/v1/");
        PublicMediaDelivery.AddClient(services, AIgatewayProvider.Assets);
        return services.AddProvider<AIgatewayProvider>(AIgatewayProvider.Id);
    }
}

internal sealed partial class AIgatewayProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IImageModelRoutingProvider
{
    internal const string Id = "aigateway";
    internal const string Assets = "aigateway-assets";

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        if (request.Tools?.Any() == false) request.Tools = null!;
    }

    private async Task<JsonElement> CatalogAsync(CancellationToken ct)
        => await cache.GetOrCreateAsync("aigateway:public-models", async entry =>
        {
            using var client = CreateClient();
            // The upstream model catalog is public; never attach a user's key to this shared lookup.
            var result = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
            var models = result.ValueKind == JsonValueKind.Array ? result : Property(result, "data");
            if (models.ValueKind != JsonValueKind.Array) throw new JsonException("AIgateway returned no model catalog.");
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);
            return models;
        });

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var item in Array(await CatalogAsync(ct)))
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var rates = ProviderPrices.ReadPair(Property(item, "pricing"), "input_per_million", "output_per_million");
            if (rates is not null) { rates.Input /= 1_000_000m; rates.Output /= 1_000_000m; }
            yield return new()
            {
                Id = id, Name = String(item, "name") ?? id, OwnedBy = String(item, "owned_by") ?? Id,
                Type = ModelType(item, id), Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Count(item, "context_window") ?? Count(item, "context_length"),
                MaxTokens = Count(item, "max_output_length") ?? Count(item, "max_output_tokens"), Pricing = rates
            };
        }
    }

    internal async Task<string> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        _ = ApiKey();
        var entry = Array(await CatalogAsync(ct)).FirstOrDefault(item => String(item, "id") == model);
        return ModelType(entry, model);
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => await ResolveModelTypeAsync(model, ct) == "image";

    private static int? Count(JsonElement value, string field)
        => Property(value, field) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var count) ? count : null;

    private static string ModelType(JsonElement entry, string id) => (String(entry, "type") ?? String(entry, "modality"))?.ToLowerInvariant() switch
    {
        "text" or "chat" or "language" or "text-to-text" => "language",
        "image" or "text-to-image" or "image-to-image" => "image",
        "speech" or "tts" or "text-to-speech" => "speech",
        "transcription" or "asr" or "stt" or "speech-to-text" => "transcription",
        "video" or "text-to-video" or "image-to-video" => "video",
        "embedding" or "embeddings" => "embedding",
        _ => GuessModelType(id)
    };

    private static string GuessModelType(string id)
    {
        var name = id[(id.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (name.Contains("transcri") || name.StartsWith("whisper") || name.Split('-').Contains("stt")) return "transcription";
        if (name.Split('-').Contains("tts") || name.StartsWith("eleven_") || name.StartsWith("speech-")) return "speech";
        if (name.Contains("embedding") || name.StartsWith("embed-")) return "embedding";
        if (name.Contains("video") || name.StartsWith("sora-") || name.StartsWith("veo-") || name.StartsWith("kling-")) return "video";
        if (name.StartsWith("gpt-image") || name.StartsWith("dall-e") || name.StartsWith("imagen-") || name.StartsWith("flux-")
            || name.Contains("-image-generation") || name.EndsWith("-image") || name.StartsWith("seedream-")) return "image";
        return "language";
    }
}
