using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class OllamaProviderRegistration
{
    public static IServiceCollection AddOllama(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OllamaProvider.Id, "https://ollama.com/v1/");
        return services.AddProvider<OllamaProvider>(OllamaProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class OllamaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider
{
    internal const string Id = "ollama";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    protected override bool HasPublicCatalog => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);
}
