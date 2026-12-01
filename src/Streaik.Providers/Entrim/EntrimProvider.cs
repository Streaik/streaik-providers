using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class EntrimRegistration
{
    public static IServiceCollection AddEntrim(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EntrimProvider.Id, "https://api.entrim.ai/v1/");
        return services.AddProvider<EntrimProvider>(EntrimProvider.Id);
    }
}

internal sealed class EntrimProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "entrim";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var body = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(body, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model) continue;
            var price = Property(item, "pricing");
            var rates = ProviderPrices.ReadPair(price, "prompt", "completion"); // Entrim quotes per-token prices.
            if (rates is not null && ProviderPrices.TokenPrice(Property(price, "input_cache_read")) is >= 0 and var cached)
                rates.InputCacheRead = cached;
            yield return new()
            {
                Id = model, Name = String(item, "name") ?? model, OwnedBy = String(item, "owned_by") ?? Id,
                Type = "language", Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Limit(item, "context_length"), MaxTokens = Limit(item, "max_output_length"), Pricing = rates
            };
        }
    }

    private static int? Limit(JsonElement item, string field)
        => Property(item, field) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var limit) ? limit : null;
}
