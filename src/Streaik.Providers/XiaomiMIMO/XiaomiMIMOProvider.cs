using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class XiaomiMIMOProviderRegistration
{
    public static IServiceCollection AddXiaomiMIMO(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, XiaomiMIMOProvider.Id, "https://api.xiaomimimo.com/v1/");
        return services.AddProvider<XiaomiMIMOProvider>(XiaomiMIMOProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class XiaomiMIMOProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider,
      ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "xiaomimimo";
    private const string Tts = "mimo-v2.5-tts";
    private const string VoiceDesign = Tts + "-voicedesign";
    private const string VoiceClone = Tts + "-voiceclone";
    private const string Asr = "mimo-v2.5-asr";
    protected override bool AcceptChatOptionEnvelopes => true;
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public bool IsSpeechModel(string model) => model is Tts or VoiceDesign or VoiceClone;
    public bool IsTranscriptionModel(string model) => model == Asr;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            model.Type = IsSpeechModel(model.Id) ? "speech" : IsTranscriptionModel(model.Id) ? "transcription"
                : model.Type is null or "model" ? "language" : model.Type;
            yield return model;
        }
    }
}
