using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.LovelyRouter;

public static class LovelyRouterRegistration
{
    public static IServiceCollection AddLovelyRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LovelyRouterProvider.Id, "https://lovelyrouter.com/v1/");
        return services.AddProvider<LovelyRouterProvider>(LovelyRouterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class LovelyRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IMessagesProvider, IResponsesProvider
{
    internal const string Id = "lovelyrouter";
    internal static bool UsesMessages(string model) => model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase);
    internal static bool UsesResponses(string model) => model.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase);
    protected override bool AcceptChatOptionEnvelopes => true;
    public bool UsesScopedChatOptions => true;

    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true, prepare: (path, body) =>
        {
            if (path == "responses") NativeMediaOptions.Set(body, "store", false);
        });

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        foreach (var item in Array(Property(root, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            yield return new() { Id = id, Type = "language", Name = String(item, "display_name") ?? id,
                OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"),
                Created = ProviderModelJson.ReadCreated(item), ContextWindow = ReadContextWindow(item), Pricing = Pricing(item) };
        }
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        if (Rate("input") is not { } input || Rate("output") is not { } output) return null;
        return new() { Input = input, Output = output, InputCacheRead = Rate("cache_read") ?? input, InputCacheWrite = Rate("cache_write") ?? input };

        decimal? Rate(string name) => ProviderPrices.TokenPrice(Property(pricing, name)) / 1_000_000m;
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
}
