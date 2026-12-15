using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers.OnlyPixAI;

public static class OnlyPixAIRegistration
{
    public static IServiceCollection AddOnlyPixAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OnlyPixAIProvider.Id, "https://api.onlypixai.com/");
        PublicMediaDelivery.AddClient(services, OnlyPixAIProvider.Assets);
        return services.AddProvider<OnlyPixAIProvider>(OnlyPixAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class OnlyPixAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "onlypixai";
    internal const string Assets = "onlypixai-assets";
    protected override bool AcceptChatOptionEnvelopes => true;

    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, messagesPath: "anthropic/v1/messages",
        responsesPath: "v1/responses", defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true);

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
            if (model.Id.Contains("audio/minimax-voice-cloning", StringComparison.OrdinalIgnoreCase)) continue;
            if (IsSpeechModel(model.Id)) model.Type = "speech";
            else if (IsImageModel(model.Id)) model.Type = "image";
            else if (model.Id.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) model.Type = "video";
            yield return model;
        }
    }
}
