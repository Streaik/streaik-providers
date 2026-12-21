using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;

namespace Streaik.Providers;

public static class TheOldAPIRegistration
{
    public static IServiceCollection AddTheOldAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TheOldAPIProvider.Id, "https://theoldllm.com/v1/");
        return services.AddProvider<TheOldAPIProvider>(TheOldAPIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class TheOldAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "theoldapi";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    protected override bool AcceptChatOptionEnvelopes => true;

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
}
