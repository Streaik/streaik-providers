using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NexosAIRegistration
{
    public static IServiceCollection AddNexosAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NexosAIProvider.Id, "https://api.nexos.ai/v1/");
        PublicMediaDelivery.AddClient(services, NexosAIProvider.Assets);
        return services.AddProvider<NexosAIProvider>(NexosAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class NexosAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true), INativeChatOptionsProvider
{
    internal const string Id = "nexosai";
    internal const string Assets = "nexosai-assets";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) yield break;
        var body = await FetchModelsAsync(key, ct);
        var seen = new HashSet<(string, string)>();
        foreach (var row in Array(Property(body, "data")))
        {
            if (String(row, "nexos_model_id") is not { } model || string.IsNullOrWhiteSpace(model)
                || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            var price = Property(row, "pricing");
            var pricing = ProviderPrices.ReadPair(price, "input_cost_per_token", "output_cost_per_token");
            if (pricing is not null)
            {
                pricing.InputCacheRead = ProviderPrices.TokenPrice(Property(price, "cache_read_cost_per_token"));
                pricing.InputCacheWrite = ProviderPrices.TokenPrice(Property(price, "cache_write_cost_per_token"));
            }
            foreach (var type in ModelTypes(row))
                if (seen.Add((model, type)))
                    yield return new() { Id = model, Name = String(row, "name") ?? model, Type = type,
                        OwnedBy = String(row, "owned_by") ?? Id, Description = String(row, "description"),
                        ContextWindow = ReadContextWindow(row), MaxTokens = ReadMaxTokens(row),
                        Pricing = pricing, Created = ProviderModelJson.ReadCreated(row) };
        }
    }

    private static IEnumerable<string> ModelTypes(JsonElement row)
    {
        var type = String(row, "mode") ?? String(row, "type");
        return type?.ToLowerInvariant() switch
        {
            "image_generation" or "image" => ["image"],
            "audio_speech" or "text_to_speech" or "speech" or "tts" => ["speech"],
            "audio_transcription" or "speech_to_text" or "transcription" or "stt" => ["transcription"],
            "embedding" or "rerank" or "video" or "realtime" => [],
            _ => ["language"]
        };
    }
}
