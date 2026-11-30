using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AIBadgrProviderRegistration
{
    public static IServiceCollection AddAIBadgr(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AIBadgrProvider.Id, "https://aibadgr.com/v1/");
        return services.AddProvider<AIBadgrProvider>(AIBadgrProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class AIBadgrProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IMessagesProvider, INativeChatOptionsProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider, ISpeechProvider, IChatAudioRoutingProvider,
      ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "aibadgr";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");
    private static readonly (string Id, string Name, string Type)[] MediaModels =
        [("tts", "AIBadgr TTS", "speech"), ("stt", "AIBadgr STT", "transcription"), ("image", "AIBadgr Image", "image")];

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(MediaType(model) == "image");

    public bool IsSpeechModel(string model) => MediaType(model) == "speech";
    public bool IsTranscriptionModel(string model) => MediaType(model) == "transcription";

    private static string? MediaType(string model)
        => MediaModels.FirstOrDefault(entry => entry.Id.Equals(model, StringComparison.OrdinalIgnoreCase)).Type;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            if (MediaType(model.Id) is { } type) model.Type = type;
            yield return model;
        }
        foreach (var (id, name, type) in MediaModels)
            if (seen.Add(id)) yield return new() { Id = id, Name = name, Type = type, OwnedBy = "AIBadgr" };
    }
}
