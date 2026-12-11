using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class OpenCodeGoProviderRegistration
{
    public static IServiceCollection AddOpenCodeGo(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OpenCodeGoProvider.Id, "https://opencode.ai/zen/go/v1/");
        return services.AddProvider<OpenCodeGoProvider>(OpenCodeGoProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class OpenCodeGoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "opencodego";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id,
        defaultAnthropicVersion: "2023-06-01", messagesApiKeyHeader: true);

    protected override bool HasPublicCatalog => true;

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
}
