using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Routeway;

public static class RoutewayRegistration
{
    public static IServiceCollection AddRouteway(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RoutewayProvider.Id, "https://api.routeway.ai/v1/");
        PublicMediaDelivery.AddClient(services, RoutewayProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<RoutewayProvider>(RoutewayProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class RoutewayProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "routeway", Assets = "routeway-assets";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);
    protected override bool AcceptChatOptionEnvelopes => true;
    public bool UsesScopedChatOptions => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var item in await CatalogAsync(ct))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var price = Property(item, "pricing");
            var input = ProviderPrices.TokenPrice(Property(Property(price, "input"), "price_per_token_usd"));
            var output = ProviderPrices.TokenPrice(Property(Property(price, "output"), "price_per_token_usd"));
            var image = (String(item, "api") ?? String(item, "type")) switch
            {
                "image" or "image_generation" => true,
                "language" or "chat" => false,
                _ => IsDefaultImageModel(id)
            };
            yield return new() { Id = id, Type = image ? "image" : "language", Name = String(item, "short_name") ?? String(item, "name") ?? id,
                OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"),
                ContextWindow = ReadContextWindow(item), MaxTokens = ReadMaxTokens(item),
                Pricing = input is >= 0 && output is >= 0 ? new() { Input = input.Value, Output = output.Value } : null };
        }
    }

    private async Task<JsonElement[]> CatalogAsync(CancellationToken ct)
        => (await cache.GetOrCreateAsync((Id, "models"), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);
            using var client = CreateClient();
            var raw = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
            if (Property(raw, "data") is not { ValueKind: JsonValueKind.Array } models) throw new JsonException("Missing Routeway model catalog.");
            return models.EnumerateArray().ToArray();
        }))!;

    internal static bool IsDefaultImageModel(string id)
        => id[(id.LastIndexOf('/') + 1)..].ToLowerInvariant() is "dall-e-2" or "dall-e-3" or "gpt-image-1" or "gpt-image-1-mini" or "gpt-image-1.5";

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
}
