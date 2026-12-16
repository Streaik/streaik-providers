using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Thalam;

public static class ThalamRegistration
{
    public static IServiceCollection AddThalam(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ThalamProvider.Id, "https://api.thalam.ai/v1/");
        PublicMediaDelivery.AddClient(services, ThalamProvider.Assets);
        return services.AddProvider<ThalamProvider>(ThalamProvider.Id);
    }
}

internal sealed partial class ThalamProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageModelRoutingProvider,
      IStreamingImagesProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider, IVideoProvider
{
    internal const string Id = "thalam", Assets = "thalam-assets";

    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        foreach (var row in Array(Property(await FetchModelsAsync(key, ct), "data")))
            if (String(row, "id") is { Length: > 0 } model && Property(row, "active").ValueKind != JsonValueKind.False)
                yield return new() { Id = model, Name = String(row, "display_name") ?? String(row, "name") ?? model,
                    Type = ModelType(row, model), OwnedBy = String(row, "owned_by") ?? "Thalam",
                    Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row),
                    ContextWindow = ProviderModelJson.ReadInt32(row, "context_length") };
    }

    // The gateway uses live catalog types when available, with these legacy ID conventions as a fallback.
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(GuessType(model) == "image");
    public bool IsSpeechModel(string model) => GuessType(model) == "speech";
    public bool IsTranscriptionModel(string model) => false;
    internal static bool IsVideoModel(string model) => GuessType(model) == "video";

    private static string ModelType(JsonElement row, string id)
    {
        foreach (var field in new[] { "type", "model_type", "modelType", "capability", "capabilities", "modality", "modalities" })
        {
            var value = Property(row, field);
            var type = Describe(value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Join(' ', Array(value)
                .Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString())));
            if (type is not null) return type;
        }
        var capabilities = Property(row, "capabilities");
        foreach (var name in new[] { "video", "image", "speech", "audio", "language", "chat" })
            if (Property(capabilities, name).ValueKind == JsonValueKind.True) return Describe(name)!;
        return GuessType(id);
    }

    private static string? Describe(string value) => Contains(value, "video", "t2v", "i2v") ? "video"
        : Contains(value, "chat", "language", "llm") ? "language"
        : Contains(value, "image") ? "image" : Contains(value, "speech", "audio", "tts") ? "speech"
        : Contains(value, "text") ? "language" : null;
    private static string GuessType(string model) => Contains(model, "video", "t2v", "i2v", "wan-", "wan2", "seedance", "kling", "hailuo", "pixverse", "vidu", "motion-control") ? "video"
        : Contains(model, "image", "seedream", "flux", "kontext") ? "image"
        : Contains(model, "speech", "tts", "eleven", "fish-audio") ? "speech" : "language";
    private static bool Contains(string value, params string[] names) => names.Any(name => value.Contains(name, StringComparison.OrdinalIgnoreCase));
}
