using System.Text.Json;
using Streaik.Messages;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Decisions;

// Chat and Messages only: do not advertise a native Responses endpoint.
internal abstract class CompatibleSystemOneChat(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : CompatibleChatProvider(clients, credentials, id, errorCode: body => String(Property(body, "error"), "code")),
      INativeChatOptionsProvider, IMessagesProvider, IDecisionsProvider
{
    private readonly BearerTextEndpoints messages = new(clients, credentials, id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly CompatibleSystemOne decisions = new(clients, credentials, id);
    protected override bool AcceptChatOptionEnvelopes => true;
    public bool UsesScopedChatOptions => true;

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.StreamMessageAsync(request, headers, ct);
    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);
    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);
}

internal class CompatibleSystemOne(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : DirectSystemOneProvider(clients, credentials, id)
{
    protected override string DecisionPath => "systemone";
    protected override bool ForwardDirectHeaders => true;
    protected override bool RequiresInstructions => ProviderId != Db60Provider.Id;
    protected override int QuestionLimit => ProviderId == Db60Provider.Id ? 32 : 64;
    protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
    protected override Task ValidateModelAsync(string model, CancellationToken ct) => Task.CompletedTask;
    protected override bool AdditionalResponseHeader(string name) => base.AdditionalResponseHeader(name)
        || ProviderId == Db60Provider.Id && name.ToLowerInvariant() is "x-credit-charged" or "x-billing-tx";
    protected override JsonElement BuildPayload(string model, JsonElement state, JsonElement images, JsonElement textState,
        Dictionary<string, object> questions) => JsonSerializer.SerializeToElement(new { model, state, questions }, WireJson);
}
