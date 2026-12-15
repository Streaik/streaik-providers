using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VikasitRegistration
{
    public static IServiceCollection AddVikasit(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VikasitProvider.Id, "https://vikasit.ai/zen/v1/");
        return services.AddProvider<VikasitProvider>(VikasitProvider.Id);
    }
}

internal sealed class VikasitProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "vikasit";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var raw = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(raw, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id) continue;
            var limit = Property(item, "limit");
            var cost = Property(item, "cost");
            var price = ProviderPrices.ReadPair(cost, "input", "output");
            if (price is not null)
            {
                price.Input /= 1_000_000m;
                price.Output /= 1_000_000m;
                if (ProviderPrices.TokenPrice(Property(cost, "cacheRead")) is >= 0m and var cache)
                    price.InputCacheRead = cache / 1_000_000m;
            }
            yield return new Model
            {
                Id = id, Name = String(item, "name") ?? id, OwnedBy = String(item, "owned_by") ?? "Vikasit",
                Type = "language", Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = ProviderModelJson.ReadInt32(limit, "context"), MaxTokens = ProviderModelJson.ReadInt32(limit, "output"), Pricing = price
            };
        }
    }
}
