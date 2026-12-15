using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class OpenferenceRegistration
{
    public static IServiceCollection AddOpenference(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OpenferenceProvider.Id, "https://api.openference.com/v1/");
        return services.AddProvider<OpenferenceProvider>(OpenferenceProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class OpenferenceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider
{
    internal const string Id = "openference";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);

    public Task<Responses.ResponseResult> CreateResponseAsync(Responses.ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<Responses.Streaming.ResponseStreamPart> StreamResponseAsync(Responses.ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<Messages.MessagesResponse> CreateMessageAsync(Messages.MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<Messages.MessageStreamPart> StreamMessageAsync(Messages.MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var catalog = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(catalog, "data")))
        {
            if (String(item, "id") is not { } id || string.IsNullOrWhiteSpace(id)) continue;
            var price = Property(item, "pricing");
            var pricing = ProviderPrices.ReadPair(price, "prompt", "completion");
            if (pricing is not null && ProviderPrices.TokenPrice(Property(price, "cache_read")) is >= 0 and var cached)
                pricing.InputCacheRead = cached;
            yield return new()
            {
                Id = id, Name = String(item, "name") ?? id, OwnedBy = String(item, "owned_by") ?? Id,
                Type = String(item, "type") ?? "language", Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Integer(item, "context_length"), MaxTokens = Integer(item, "max_output_tokens"), Pricing = pricing
            };
        }
    }

    private static int? Integer(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}
