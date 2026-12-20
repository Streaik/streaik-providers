using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

// Implement only native capabilities. Each uses its own wire contract.
public interface IChatCompletionsProvider
{
    Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
    IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
}

// Optional, provider-internal backend for translated chat protocols when it differs from the native Chat Completions route.
public interface IChatBridgeProvider
{
    IChatCompletionsProvider ChatBridge { get; }
}

// Opt in to forwarding provider-scoped Vercel settings to the native chat protocol.
public interface INativeChatOptionsProvider
{
    /// <summary>The Chat Completions adapter consumes options under its provider ID instead of as protocol fields.</summary>
    bool UsesScopedChatOptions => false;
}

public interface IResponsesProvider
{
    Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
    IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
}

public interface IMessagesProvider
{
    Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
    IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
}

public interface IModelListingProvider
{
    // Tags are Streaik classifications (realtime, agent, voice, translate), not upstream metadata.
    IAsyncEnumerable<Model> ListModelsAsync(CancellationToken cancellationToken);
}

/// <summary>A catalog backed by host authentication instead of a provider API key.</summary>
public interface IHostAuthenticatedModelProvider : IModelListingProvider;

public interface IProviderCredentials
{
    string? GetApiKey(string providerId);
}

// Opt-in for local, public test fixtures. No upstream credentials or private artifacts.
public interface ILocalFixtureProvider { }

public sealed class ProviderCredentialException(string providerId)
    : Exception($"No credentials configured for provider '{providerId}'.");
