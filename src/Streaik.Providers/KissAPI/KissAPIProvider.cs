using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;

namespace Streaik.Providers.KissAPI;

public static class KissAPIRegistration
{
    public static IServiceCollection AddKissAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KissAPIProvider.Id, "https://api.kissapi.ai/");
        return services.AddProvider<KissAPIProvider>(KissAPIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class KissAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "kissapi";
    private readonly BearerTextEndpoints messages = new(clients, credentials, Id, prefix: "v1/",
        defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true);

    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.StreamMessageAsync(request, headers, ct);
}
