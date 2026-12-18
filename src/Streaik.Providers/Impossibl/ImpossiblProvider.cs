using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Impossibl;

public static class ImpossiblProviderRegistration
{
    public static IServiceCollection AddImpossibl(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ImpossiblProvider.Id, "https://api.impossibl.com/v1/");
        PublicMediaDelivery.AddClient(services, ImpossiblProvider.Assets);
        return services.AddProvider<ImpossiblProvider>(ImpossiblProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class ImpossiblProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider
{
    internal const string Id = "impossibl", Assets = "impossibl-assets";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    protected override ModelPricing? Pricing(JsonElement model)
    {
        const decimal perMillion = 1_000_000m;
        var prices = Property(model, "pricing");
        if (ProviderPrices.ReadPair(prices, "input_per_mtok_usd", "output_per_mtok_usd") is not { } rates) return null;
        rates.Input /= perMillion;
        rates.Output /= perMillion;
        if (ProviderPrices.TokenPrice(Property(prices, "cached_input_per_mtok_usd")) is >= 0 and var cached)
            rates.InputCacheRead = cached / perMillion;
        return rates;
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
