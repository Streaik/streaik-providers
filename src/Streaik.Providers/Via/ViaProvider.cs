using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class ViaRegistration
{
    public static IServiceCollection AddVia(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ViaProvider.Id, "https://useviaapi.com/_api/inf/v1/");
        InferenceResponseHeaders.Register(services, ViaProvider.Id, ViaProvider.CostHeader,
            "x-via-prompt-tokens", "x-via-cached-prompt-tokens", "x-via-completion-tokens");
        return services.AddProvider<ViaProvider>(ViaProvider.Id, "anthropic-version");
    }
}

internal sealed class ViaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : StatelessTextRouterProvider(clients, credentials, Id)
{
    internal const string Id = "via";
    internal const string CostHeader = "x-via-cost-usd";
    internal const string CostComment = "via-cost-usd=";
    protected override bool SupportsCompletions => true;

    protected override Task<Receipt> TextReceiptAsync(HttpResponseMessage response, JsonElement raw, string path,
        bool stream, JsonElement counts, CancellationToken ct)
    {
        var amount = stream ? ReportedProviderCost.Amount(counts) : HeaderCost(response, CostHeader);
        return Task.FromResult(new Receipt(amount, default, new()));
    }
}
