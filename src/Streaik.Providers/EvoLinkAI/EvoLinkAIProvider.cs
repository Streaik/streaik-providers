using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.EvoLinkAI;

public static class EvoLinkAIRegistration
{
    public static IServiceCollection AddEvoLinkAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EvoLinkAIProvider.Id, "https://api.evolink.ai/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, EvoLinkAIProvider.Uploads, "https://files-api.evolink.ai/api/v1/");
        PublicMediaDelivery.AddClient(services, EvoLinkAIProvider.Assets);
        return services.AddProvider<EvoLinkAIProvider>(EvoLinkAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class EvoLinkAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages")
{
    internal const string Id = "evolinkai";
    internal const string Uploads = "evolinkai-uploads";
    internal const string Assets = "evolinkai-assets";
    private const string Auto = "evolink/auto";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            model.Type = ModelType(model.Id, model.Type);
            yield return model;
        }
        if (seen.Add(Auto)) yield return new() { Id = Auto, Name = "EvoLink Auto", OwnedBy = "EvoLinkAI", Type = "language",
            Description = "Smart Model Routing. EvoLink Auto intelligent model routing." };
    }

    internal static string ModelType(string model, string? type = null)
    {
        var name = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return type?.ToLowerInvariant() switch
        {
            "image" or "image_generation" or "image-generation" => "image",
            "video" or "video_generation" or "video-generation" => "video",
            "tts" or "speech" or "text_to_speech" or "text-to-speech" => "speech",
            "language" or "chat" or "text" or "llm" => "language",
            _ when name.Contains("tts", StringComparison.Ordinal) || name.StartsWith("speech-") => "speech",
            _ when name.Contains("video", StringComparison.Ordinal) || name.StartsWith("veo") || name.StartsWith("sora")
                || name.StartsWith("kling") || name.StartsWith("seedance") || name.StartsWith("vidu") => "video",
            _ when name.Contains("-image", StringComparison.Ordinal) || name.StartsWith("flux") || name.StartsWith("seedream")
                || name.StartsWith("dall-e") || name.StartsWith("imagen") || name.StartsWith("nano-banana") => "image",
            _ => "language"
        };
    }
}
