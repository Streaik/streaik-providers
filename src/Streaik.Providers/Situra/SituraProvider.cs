using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Situra;

public static class SituraRegistration
{
    public static IServiceCollection AddSitura(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SituraProvider.Id, "https://api.situra.ai/");
        return services.AddProvider<SituraProvider>(SituraProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class SituraProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IMessagesProvider
{
    internal const string Id = "situra";
    private readonly BearerTextEndpoints messages = new(clients, credentials, Id, prefix: "v1/",
        defaultAnthropicVersion: "2023-06-01", messagesApiKeyOnly: true, providerOptionsEnvelope: true, legacyMetadata: true);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.StreamMessageAsync(request, headers, ct);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, MediaHttp.Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, MediaHttp.Json, mediaOptions: true, legacyMetadata: true);
}
