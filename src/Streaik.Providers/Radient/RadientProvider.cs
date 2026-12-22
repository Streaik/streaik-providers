using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Radient;

public static class RadientProviderRegistration
{
    public static IServiceCollection AddRadient(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RadientProvider.Id, "https://api.radienthq.com/v1/");
        PublicMediaDelivery.AddClient(services, RadientProvider.Assets);
        return services.AddProvider<RadientProvider>(RadientProvider.Id);
    }
}

internal sealed partial class RadientProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IChatAudioRoutingProvider
{
    internal const string Id = "radient", Assets = "radient-assets";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var imageListed = false;
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Id.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase)) model.Id = model.Id[(Id.Length + 1)..];
            if (string.IsNullOrWhiteSpace(model.Id)) continue;
            if (model.Id == "image") imageListed = true;
            yield return model;
        }
        if (!imageListed)
            yield return new() { Id = "image", Name = "Radient Image", OwnedBy = "Radient", Type = "image",
                Description = "Radient automatic image generation and image-to-image routing." };
    }

    public bool IsSpeechModel(string model) => HasModelPart(model, "tts", "kokoro", "orpheus", "cartesia", "chatterbox");
    public bool IsTranscriptionModel(string model) => HasModelPart(model, "whisper", "transcribe", "transcription", "stt", "asr", "voxtral") && !IsSpeechModel(model);

    protected override string ReadModelType(JsonElement row) => String(row, "type")?.Trim().ToLowerInvariant() switch
    {
        "asr" or "stt" or "speech-to-text" or "transcription" => "transcription",
        "tts" or "text-to-speech" or "speech" => "speech",
        "image" => "image",
        "chat" or "text" or "llm" or "language" => "language",
        _ => String(row, "id") is not { } model ? "language"
            : IsTranscriptionModel(model) ? "transcription" : IsSpeechModel(model) ? "speech"
            : model.Split('/')[^1] == "image" ? "image" : "language"
    };

    protected override ModelPricing? Pricing(JsonElement row)
    {
        var pricing = Property(row, "pricing");
        var rate = ProviderPrices.ReadPair(pricing, "prompt", "completion");
        if (rate is not null) rate.InputCacheRead = ProviderPrices.TokenPrice(Property(pricing, "input_cache_read"));
        return rate;
    }

    private static bool HasModelPart(string model, params string[] labels)
        => model.Split('/')[^1].Split('-', '_', '.').Any(part => labels.Contains(part, StringComparer.OrdinalIgnoreCase));
}
