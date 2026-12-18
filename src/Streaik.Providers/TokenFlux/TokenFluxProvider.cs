using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.TokenFlux;

public static class TokenFluxRegistration
{
    public static IServiceCollection AddTokenFlux(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TokenFluxProvider.Id, "https://tokenflux.ai/v1/");
        return services.AddProvider<TokenFluxProvider>(TokenFluxProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class TokenFluxProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IMessagesProvider
{
    internal const string Id = "tokenflux";
    private readonly BearerTextEndpoints messages = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.StreamMessageAsync(request, headers, ct);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        decimal? Rate(string name) => ProviderPrices.TokenPrice(Property(pricing, name)) is >= 0 and var rate ? rate : null;
        var input = Rate("prompt");
        var output = Rate("completion");
        var read = Rate("input_cache_read");
        var write = Rate("input_cache_write");
        return input is null && output is null && read is null && write is null ? null : new()
        {
            Input = input ?? 0m, Output = output ?? 0m, InputCacheRead = read, InputCacheWrite = write
        };
    }
}
