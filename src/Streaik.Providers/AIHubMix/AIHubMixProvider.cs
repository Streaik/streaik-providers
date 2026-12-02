using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers.AIHubMix;

public static class AIHubMixRegistration
{
    public static IServiceCollection AddAIHubMix(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AIHubMixProvider.Id, "https://aihubmix.com/v1/");
        PublicMediaDelivery.AddClient(services, AIHubMixProvider.Assets);
        return services.AddProvider<AIHubMixProvider>(AIHubMixProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class AIHubMixProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider, IChatAudioRoutingProvider
{
    internal const string Id = "aihubmix";
    internal const string Assets = "aihubmix-assets";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        batchOnlyModel: "whisper-1", includeResponseMetadata: true);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type == "model")
                model.Type = IsTranscriptionModel(model.Id) ? "transcription" : IsSpeechModel(model.Id) ? "speech"
                    : IsVideoModel(model.Id) ? "video" : IsImageModel(model.Id) ? "image"
                    : ModelName(model.Id).Contains("embedding", StringComparison.Ordinal) ? "embedding" : "language";
            yield return model;
        }
    }

    public bool IsSpeechModel(string model)
    {
        var name = ModelName(model);
        return name.StartsWith("tts-", StringComparison.Ordinal) || name.EndsWith("-tts", StringComparison.Ordinal)
            || name.Contains("-tts-", StringComparison.Ordinal);
    }

    public bool IsTranscriptionModel(string model)
    {
        var name = ModelName(model);
        return name.StartsWith("whisper", StringComparison.Ordinal) || name.Contains("transcrib", StringComparison.Ordinal);
    }

    internal static bool IsVideoModel(string model)
    {
        var name = ModelName(model);
        return name.StartsWith("sora-", StringComparison.Ordinal) || name.StartsWith("veo-", StringComparison.Ordinal)
            || name.Contains("-video-", StringComparison.Ordinal) || name.EndsWith("-video", StringComparison.Ordinal);
    }

    private static bool IsImageModel(string model)
    {
        var name = ModelName(model);
        return name.StartsWith("gpt-image-", StringComparison.Ordinal) || name.StartsWith("dall-e-", StringComparison.Ordinal)
            || name.StartsWith("imagen-", StringComparison.Ordinal) || name.StartsWith("flux-", StringComparison.Ordinal)
            || name.StartsWith("doubao-seedream-", StringComparison.Ordinal) || name.Contains("-image-generation", StringComparison.Ordinal)
            || name.StartsWith("gemini-", StringComparison.Ordinal) && (name.EndsWith("-image", StringComparison.Ordinal) || name.Contains("-image-", StringComparison.Ordinal));
    }

    private static string ModelName(string model) => model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
}
