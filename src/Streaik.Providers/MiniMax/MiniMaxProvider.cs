using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class MiniMaxProviderRegistration
{
    public static IServiceCollection AddMiniMax(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MiniMaxProvider.Id, "https://api.minimax.io/");
        PublicMediaDelivery.AddClient(services, MiniMaxProvider.Assets);
        return services.AddProvider<MiniMaxProvider>(MiniMaxProvider.Id);
    }
}

internal sealed partial class MiniMaxProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), INativeChatOptionsProvider,
      IResponsesProvider, IMessagesProvider, IImageModelRoutingProvider, IChatAudioRoutingProvider
{
    internal const string Id = "minimax";
    internal const string Assets = "minimax-assets";
    private const string AsrModel = "asr-1.0";
    private static readonly HashSet<string> TextModels = new(StringComparer.OrdinalIgnoreCase)
        { "MiniMax-M4", "MiniMax-M4-Highspeed", "MiniMax-M3.1-Flash", "DeepSeek-Flash" };
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        messagesPath: "anthropic/v1/messages", responsesPath: "v1/responses");

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<(string, string)>();
        await foreach (var model in StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct))
            if (model.Type != "language" && seen.Add((model.Id, model.Type))) yield return model;
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!TextModels.Contains(model.Id) || !seen.Add((model.Id, "language"))) continue;
            model.Type = "language";
            model.ContextWindow ??= 1_000_000;
            yield return model;
        }
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(IsH3Image(model));

    public bool IsSpeechModel(string model) => IsCurrentSpeechModel(model);
    private static bool IsCurrentSpeechModel(string model) => model is "speech-2.8-hd" or "speech-2.8-turbo";
    public bool IsTranscriptionModel(string model) => model.Equals(AsrModel, StringComparison.OrdinalIgnoreCase);
}
