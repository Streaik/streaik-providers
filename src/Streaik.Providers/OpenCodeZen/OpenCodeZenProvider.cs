using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class OpenCodeZenProviderRegistration
{
    public static IServiceCollection AddOpenCodeZen(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OpenCodeZenProvider.Id, "https://opencode.ai/zen/v1/");
        return services.AddProvider<OpenCodeZenProvider>(OpenCodeZenProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class OpenCodeZenProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider, IDecisionsProvider
{
    internal const string Id = "opencodezen";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        messagesApiKeyHeader: true, providerOptionsEnvelope: true, legacyMetadata: true);

    protected override bool HasPublicCatalog => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    public bool UsesScopedChatOptions => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Id is "jev-1.13" or "jev-1.13-free" || !seen.Add(model.Id)) continue;
            if (model.Type == "model") model.Type = "language";
            yield return model;
        }
        yield return new() { Id = "jev-1.13", Name = "Jev 1.13", OwnedBy = "TypeSafe AI", Type = "decision",
            Description = "A System One model for fast, structured decisions." };
        yield return new() { Id = "jev-1.13-free", Name = "Jev 1.13 Free", OwnedBy = "TypeSafe AI", Type = "decision",
            Description = "The limited-time free Jev 1.13 model for structured decisions." };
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
