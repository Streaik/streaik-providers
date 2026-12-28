using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;

namespace Streaik.Providers;

public static class KimrelRegistration
{
    public static IServiceCollection AddKimrel(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KimrelProvider.Id, "https://kimrel.com/api/v1/");
        return services.AddProvider<KimrelProvider>(KimrelProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class KimrelProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "kimrel";
    private readonly BearerTextEndpoints messages = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.StreamMessageAsync(request, headers, ct);
}
