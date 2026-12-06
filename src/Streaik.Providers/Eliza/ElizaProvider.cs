using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ElizaRegistration
{
    public static IServiceCollection AddEliza(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ElizaProvider.Id, "https://elizacloud.ai/api/");
        PublicMediaDelivery.AddClient(services, ElizaProvider.Assets);
        services.AddSingleton<ElizaVideoResults>();
        return services.AddProvider<ElizaProvider>(ElizaProvider.Id);
    }
}

internal sealed partial class ElizaProvider(IHttpClientFactory clients, IProviderCredentials credentials, ElizaVideoResults videoResults)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), INativeChatOptionsProvider, IImageModelRoutingProvider,
        IVideoProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "eliza";
    internal const string Assets = "eliza-assets";
    internal const string DefaultVideoModel = "fal-ai/veo3";
    private const string TranscriptionModel = "voice/stt";
    private const string DefaultVoiceModel = "eleven_multilingual_v2";
    internal const int MediaLimit = 25 * 1024 * 1024;
    private static readonly (string Id, string Name)[] Voices =
    [
        (DefaultVoiceModel, "Eleven Multilingual v2"), ("eleven_turbo_v2_5", "Eleven Turbo v2.5"),
        ("eleven_flash_v2_5", "Eleven Flash v2.5"), ("eleven_v3", "Eleven v3")
    ];

    // The public model list and private characters are separate Eliza endpoints.
    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, name) in Voices)
        {
            seen.Add(id);
            yield return new() { Id = id, Name = name, Type = "speech", OwnedBy = Id,
                Description = "Text-to-speech via the Eliza Voice API. An Eliza voice ID is required." };
        }
        seen.Add(TranscriptionModel);
        yield return new() { Id = TranscriptionModel, Name = "Eliza Voice STT", Type = "transcription", OwnedBy = Id };

        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "v1/models", _ => { }, ct);
        foreach (var row in Array(Property(root, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } id || !seen.Add(id)) continue;
            yield return new Model { Id = id, Name = String(row, "display_name") ?? String(row, "name") ?? id,
                Type = ModelType(row, id), Description = String(row, "description"), OwnedBy = String(row, "owned_by") ?? Id,
                Created = ProviderModelJson.ReadCreated(row), ContextWindow = ReadInt(row, "context_window"), MaxTokens = ReadInt(row, "max_tokens") };
        }
        if (seen.Add(DefaultVideoModel)) yield return new() { Id = DefaultVideoModel, Name = "Veo 3", Type = "video", OwnedBy = Id };
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var characters = await NativeHttp.GetAsync<JsonElement>(client, "my-agents/characters?limit=1000", Bearer(key), ct);
        foreach (var row in Array(Property(Property(characters, "data"), "characters")))
        {
            if (String(row, "id") is not { Length: > 0 } id || !seen.Add(id)) continue;
            var bio = Property(row, "bio");
            var description = bio.ValueKind == JsonValueKind.String ? bio.GetString()
                : string.Join('\n', Array(bio).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()));
            yield return new() { Id = id, Name = String(row, "name") ?? id, Description = description, Type = "language", OwnedBy = Id, Tags = ["agent"] };
        }
    }

    public bool IsSpeechModel(string model) => Voices.Any(voice => voice.Id.Equals(model, StringComparison.OrdinalIgnoreCase));
    public bool IsTranscriptionModel(string model) => model.Equals(TranscriptionModel, StringComparison.OrdinalIgnoreCase);
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageId(model));

    private static string ModelType(JsonElement row, string id)
        => (String(row, "type") ?? String(row, "category"))?.ToLowerInvariant() switch
        {
            "image" or "image_generation" or "text-to-image" => "image",
            "video" or "video_generation" or "text-to-video" => "video",
            _ when id.Equals(DefaultVideoModel, StringComparison.OrdinalIgnoreCase) => "video",
            _ when IsImageId(id) => "image",
            _ => "language"
        };

    private static bool IsImageId(string id) => id.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("fal-ai/flux", StringComparison.OrdinalIgnoreCase);

    private static int? ReadInt(JsonElement row, string name)
        => Property(row, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static Action<HttpRequestHeaders> VoiceAuth(string key) => headers => headers.Add("X-API-Key", key);
    private static HashSet<string> Fields(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);
}
