using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

internal abstract class CompatibleNativeGatewayText(IHttpClientFactory clients, IProviderCredentials credentials, string id,
    bool preserveBatchTranscriptDetails = false, bool messagesApiKeyOnly = false, Func<System.Text.Json.JsonElement, decimal?>? transcriptUsageCost = null,
    Func<HttpResponseMessage, decimal?>? transcriptCost = null, Action<Dictionary<string, System.Text.Json.JsonElement>>? transcriptFields = null,
    string? translationPath = null, Action<object, HttpResponseMessage>? observe = null)
    : CompatibleGatewayAudio(clients, credentials, id, preserveBatchTranscriptDetails: preserveBatchTranscriptDetails,
        transcriptUsageCost: transcriptUsageCost, transcriptCost: transcriptCost, transcriptFields: transcriptFields, translationPath: translationPath), IResponsesProvider, IMessagesProvider
{
    private readonly BearerTextEndpoints text = new(clients, credentials, id, messagesPath: "messages",
        defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true, messagesApiKeyOnly: messagesApiKeyOnly, observe: observe);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
}
