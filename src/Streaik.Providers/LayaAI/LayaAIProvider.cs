using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Catalog;
using Streaik.OpenAI.Models;
using Streaik.Providers.Decisions;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers;

public static class LayaAIRegistration
{
    public static IServiceCollection AddLayaAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LayaAIProvider.Id, "https://laya-model.com/");
        return services.AddProvider<LayaAIProvider>(LayaAIProvider.Id);
    }
}

internal sealed class LayaAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : StaticTextSystemOneProvider(clients, credentials, Id)
{
    internal const string Id = "layaai";
    protected override string DecisionPath => "v1/decide";
    protected override string ResolvedName(string model) => model switch
    {
        "english" => "convaiinnovations/laya",
        "multilingual" => "convaiinnovations/laya-multilingual",
        _ => throw new ProviderRequestException("Unknown LayaAI model.", 404)
    };

    private static readonly System.Text.Json.Nodes.JsonObject? Rates = ProviderCatalog.ReadPricing(Id);

    protected override Task<decimal?> DecisionCostAsync(HttpClient client, string model, JsonElement usage, CancellationToken ct)
    {
        const long unit = 1000;
        if (Property(usage, "input_tokens").ValueKind != JsonValueKind.Number ||
            Rates?[$"{Id}/{model}"]?["pricing"]?.Deserialize<ModelPricing>() is not { Input: > 0 } rate)
            return Task.FromResult<decimal?>(null);

        // Round the bill, not the native usage. Each call consumes at least one unit.
        var units = Math.Max(1L, (Integer(usage, "input_tokens") + unit - 1L) / unit);
        return Task.FromResult<decimal?>(units * unit * rate.Input);
    }
}
