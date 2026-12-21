using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Requesty;

public static class RequestyRegistration
{
    public static IServiceCollection AddRequesty(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RequestyProvider.Id, (sp, client) =>
            client.BaseAddress = new Uri(sp.RequestSetting(RequestyProvider.Id, "Region")?.ToLowerInvariant() switch
            {
                null or "eu" => "https://router.eu.requesty.ai/v1/",
                "global" => "https://router.requesty.ai/v1/",
                _ => throw new ProviderRequestException("Requesty Region must be eu or global.")
            }));
        PublicMediaDelivery.AddClient(services, RequestyProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<RequestyProvider>(RequestyProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class RequestyProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "requesty", Assets = "requesty-assets";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, sanitizeResponseMetadata: true, acceptPlainText: true, legacyMetadata: true);
    public bool UsesScopedChatOptions => true;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var item in await CatalogAsync(ct))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var type = String(item, "api") switch
            {
                "embedding" => "embedding", "image" => "image", "transcription" => "transcription", "speech" => "speech",
                "chat" or null => "language", _ => null
            };
            if (type is null) continue;
            yield return new() { Id = id, Type = type, Name = String(item, "name") ?? id,
                OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"),
                ContextWindow = ReadContextWindow(item),
                MaxTokens = Property(item, "max_output_tokens") is { ValueKind: JsonValueKind.Number } limit && limit.TryGetInt32(out var tokens)
                    ? tokens : ReadMaxTokens(item),
                Pricing = type == "language" ? ProviderPrices.ReadPair(item, "input_price", "output_price") : null };
        }
    }

    private async Task<JsonElement[]> CatalogAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        return (await cache.GetOrCreateAsync((Id, client.BaseAddress, "models/all"), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);
            var raw = await NativeHttp.GetAsync<JsonElement>(client, "models/all", static _ => { }, ct);
            if (Property(raw, "data") is not { ValueKind: JsonValueKind.Array } models) throw new JsonException("Missing Requesty model catalog.");
            return models.EnumerateArray().ToArray();
        }))!;
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        if (result.Metadata?.ContainsKey("gateway") != true)
            result.MetadataExtensions = ReportedProviderCost.Attach(result.MetadataExtensions, Cost(result.Usage));
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            part.AdditionalProperties = ReportedProviderCost.Chat(part.AdditionalProperties, Cost(part.Usage));
            yield return part;
        }
    }

    private static decimal? Cost(ChatCompletionUsage? usage)
        => ReportedProviderCost.Amount(usage?.AdditionalProperties?.FirstOrDefault(field => field.Key.Equals("cost", StringComparison.OrdinalIgnoreCase)).Value ?? default);
}
