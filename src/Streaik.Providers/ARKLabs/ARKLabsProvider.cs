using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class ARKLabsRegistration
{
    public static IServiceCollection AddARKLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ARKLabsProvider.Id, "https://api.ark-labs.cloud/api/v1/");
        PublicMediaDelivery.AddClient(services, ARKLabsProvider.Assets);
        return services.AddProvider<ARKLabsProvider>(ARKLabsProvider.Id);
    }
}

internal sealed partial class ARKLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IChatAudioRoutingProvider
{
    internal const string Id = "arklabs";
    internal const string Assets = "arklabs-assets";
    private static readonly (string Id, string Type)[] StaticModels =
        [("gpt-image-1", "image"), ("tts-1", "speech"), ("tts-1-hd", "speech"), ("gpt-4o-mini-tts", "speech")];

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            if (model.Type == "model") model.Type = IsSpeechModel(model.Id) ? "speech" : IsTranscriptionModel(model.Id) ? "transcription"
                : IsImageModel(model.Id) ? "image" : model.Id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";
            yield return model;
        }
        foreach (var (id, type) in StaticModels)
            if (seen.Add(id)) yield return new() { Id = id, Name = id, Type = type, OwnedBy = "openai" };
    }

    public bool IsSpeechModel(string model) => StaticModels.Any(item => item.Type == "speech" && item.Id == model)
        || model.Contains("/tts-", StringComparison.OrdinalIgnoreCase) || model.EndsWith("-tts", StringComparison.OrdinalIgnoreCase);

    public bool IsTranscriptionModel(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase)
        || model.EndsWith("-transcribe", StringComparison.OrdinalIgnoreCase);

    private static bool IsImageModel(string model) => model == "gpt-image-1"
        || model.StartsWith("stabilityai/stable-diffusion-", StringComparison.OrdinalIgnoreCase);
}
