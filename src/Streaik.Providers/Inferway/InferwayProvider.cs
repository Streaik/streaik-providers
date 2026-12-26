using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class InferwayRegistration
{
    public static IServiceCollection AddInferway(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, InferwayProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.inferway.ai/v1/");
            client.Timeout = TimeSpan.FromSeconds(310);
        });
        PublicMediaDelivery.AddClient(services, InferwayProvider.Assets);
        return services.AddProvider<InferwayProvider>(InferwayProvider.Id, "anthropic-version", "Idempotency-Key");
    }
}

internal sealed partial class InferwayProvider : CompatibleChatProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "inferway";
    internal const string Assets = "inferway-assets";
    private const string VerifiedDecisionModel = "typesafe/jev-1.14";
    private readonly BearerTextEndpoints messages;
    private readonly Decisions decisions;
    private (string Key, Task<JsonElement> Catalog)? catalogSnapshot;

    public InferwayProvider(IHttpClientFactory clients, IProviderCredentials credentials) : base(clients, credentials, Id)
    {
        messages = new(clients, credentials, Id);
        decisions = new(clients, credentials, ResolveModelTypeAsync);
    }

    protected override bool AcceptChatOptionEnvelopes => true;

    protected override Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        // The provider is request-scoped. Dispatch and the media adapter should see the same rate and capability snapshot.
        if (catalogSnapshot is { } snapshot && snapshot.Key == key) return snapshot.Catalog;
        var catalog = base.FetchModelsAsync(key, ct);
        catalogSnapshot = (key, catalog);
        return catalog;
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        foreach (var (id, type, row) in Entries(await FetchModelsAsync(key, ct)))
        {
            var tokenBased = type is "language" or "decision";
            yield return new Model
            {
                Id = id, Type = type, Name = String(row, "display_name") ?? String(row, "name") ?? id,
                OwnedBy = String(row, "owned_by") ?? Id, Description = String(row, "description"),
                ContextWindow = ReadContextWindow(row), MaxTokens = ReadMaxTokens(row),
                Created = ProviderModelJson.ReadCreated(row), Tags = type == "video" ? ["video"] : null,
                Pricing = tokenBased ? TextRates(row) : null
            };
        }
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        var catalog = await FetchModelsAsync(ApiKey(), ct);
        var type = Entries(catalog).Where(entry => entry.Id == model)
            .OrderBy(entry => entry.Type == "language" ? 0 : 1).Select(entry => entry.Type).FirstOrDefault();
        if (type is not null) return type;
        if (Array(Property(catalog, "async_interactions")).Any(row => String(row, "product_sku_id") == model)
            || Array(Property(catalog, "data")).Any(row => String(row, "id") == model))
            throw new ProviderRequestException("This Inferway model has no available Gateway capability.", 422);
        // This documented ID is callable directly even when the general catalog omits Decisions.
        return model == VerifiedDecisionModel ? "decision" : null;
    }

    private async Task<JsonElement> RequireMediaAsync(string model, string type, CancellationToken ct)
    {
        var catalog = await FetchModelsAsync(ApiKey(), ct);
        foreach (var entry in Entries(catalog))
            if (entry.Id == model && entry.Type == type) return entry.Row;
        throw new ProviderRequestException($"This Inferway model is not available for {type} generation.", 422);
    }

    private static IEnumerable<(string Id, string Type, JsonElement Row)> Entries(JsonElement catalog)
    {
        HashSet<(string, string)> seen = [];
        foreach (var row in Array(Property(catalog, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } id || Property(row, "available").ValueKind == JsonValueKind.False) continue;
            if (Property(row, "supports_chat_completions").ValueKind == JsonValueKind.True && seen.Add((id, "language")))
                yield return (id, "language", row);
            if (String(row, "endpoint") is "/v1/systemone" or "/v1/decisions" && seen.Add((id, "decision")))
                yield return (id, "decision", row);
        }
        foreach (var row in Array(Property(catalog, "async_interactions")))
        {
            if (String(row, "product_sku_id") is not { Length: > 0 } id || Property(row, "available").ValueKind != JsonValueKind.True
                || String(row, "interaction_contract_version") != "v1") continue;
            foreach (var (type, mode) in new[] { ("image", "t2i"), ("video", "t2v") })
                if ((String(row, "modality") == type || Contains(row, "output_modalities", type))
                    && Contains(row, "available_modes", mode) && seen.Add((id, type)))
                    yield return (id, type, row);
        }
    }

    private static ModelPricing? TextRates(JsonElement row)
    {
        var effective = Property(row, "effective_pricing");
        var list = Property(row, "pricing");
        var rate = effective.ValueKind == JsonValueKind.Object ? effective : list;
        if ((String(rate, "currency") ?? String(row, "currency")) != "USD"
            || Property(effective, "long_context").ValueKind == JsonValueKind.Object
            || Property(list, "long_context").ValueKind == JsonValueKind.Object
            || Rate(rate, "input") is not { } input || Rate(rate, "output") is not { } output) return null;
        // ModelPricing is per token. Never collapse separate cache-write TTL prices into one rate.
        return new ModelPricing { Input = input / 1_000_000, Output = output / 1_000_000,
            InputCacheRead = Rate(rate, "cached_input") / 1_000_000 };
    }

    private static decimal? Rate(JsonElement source, string name)
    {
        var value = Property(source, name);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        return decimal.TryParse(String(source, name), NumberStyles.Float, CultureInfo.InvariantCulture, out number) ? number : null;
    }

    private static bool Contains(JsonElement source, string name, string value)
        => Array(Property(source, name)).Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == value);
}
