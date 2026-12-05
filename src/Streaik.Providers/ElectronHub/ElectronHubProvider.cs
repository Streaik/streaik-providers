using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ElectronHub;

public static class ElectronHubRegistration
{
    public static IServiceCollection AddElectronHub(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ElectronHubProvider.Id, "https://api.electronhub.ai/v1/");
        PublicMediaDelivery.AddClient(services, ElectronHubProvider.Assets);
        return services.AddProvider<ElectronHubProvider>(ElectronHubProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class ElectronHubProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages"), IChatAudioRoutingProvider
{
    internal const string Id = "electronhub";
    internal const string Assets = Id + "-assets";

    // The legacy UI routes transcription models to the transcription endpoint, not Chat Completions.
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => TranscriptionName(model);

    private static bool TranscriptionName(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase)
        || model.Contains("transcribe", StringComparison.OrdinalIgnoreCase)
        || model.EndsWith("-stt", StringComparison.OrdinalIgnoreCase);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var catalog = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(catalog, "data")))
        {
            if (String(item, "id") is not { } model || string.IsNullOrWhiteSpace(model)) continue;
            var kind = String(item, "type")?.ToLowerInvariant();
            var type = kind switch
            {
                "transcription" or "stt" or "audio_transcription" => "transcription",
                "speech" or "tts" => "speech",
                "text" or "chat" => "language",
                _ when TranscriptionName(model) => "transcription",
                null or "model" => "language",
                _ => kind
            };
            yield return new Model { Id = model, Name = String(item, "name") ?? model, Description = String(item, "description"),
                OwnedBy = String(item, "owned_by") ?? Id, Type = type, Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Property(item, "tokens") is { ValueKind: JsonValueKind.Number } context && context.TryGetInt32(out var tokens) ? tokens : null,
                Pricing = Pricing(item) };
        }
    }

    protected override ModelPricing? Pricing(JsonElement item)
    {
        var pricing = Property(item, "pricing");
        if (ProviderPrices.ReadPair(pricing, "input", "output") is not { Input: > 0, Output: > 0 } price) return null;
        var scale = String(pricing, "type") switch { "per_thousand_tokens" => 1_000m, "per_million_tokens" => 1_000_000m, _ => 1m };
        price.Input /= scale;
        price.Output /= scale;
        return price;
    }
}
