using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PowerspringRegistration
{
    public static IServiceCollection AddPowerspring(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PowerspringProvider.Id, "https://api.powerspring.eu/v1/");
        InferenceResponseHeaders.Register(services, PowerspringProvider.Id, PowerspringProvider.CostHeader);
        return services.AddProvider<PowerspringProvider>(PowerspringProvider.Id, "anthropic-version");
    }
}

internal sealed class PowerspringProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : TextRouterProvider(clients, credentials, Id)
{
    internal const string Id = "powerspring";
    internal const string CostHeader = "x-powerspring-cost-eur";
    private static readonly Offering All = new(Chat: true, Responses: true, Messages: true);
    internal override Task<Offering> ResolveAsync(string model, CancellationToken ct) => Task.FromResult(All);

    protected override Offering Describe(JsonElement row) => All;
    protected override bool IsModelAvailable(JsonElement row) => String(row, "status") != "paused";

    protected override string ReadModelDescription(JsonElement row)
    {
        // The shared rate card is USD-only. Keep the native price range, not a fictitious fixed USD rate.
        var pricing = Property(row, "pricing");
        var details = new List<string>();
        if (String(row, "status") is { } status) details.Add(status);
        if (String(pricing, "currency") is null or "EUR")
            foreach (var side in new[] { "input", "output" })
            {
                var name = side + "_per_million";
                if (ReportedProviderCost.Amount(Property(pricing, name)) is not { } low) continue;
                var high = ReportedProviderCost.Amount(Property(pricing, name + "_max"));
                details.Add(high > low ? FormattableString.Invariant($"{side} €{low}–{high}/M") : FormattableString.Invariant($"{side} €{low}/M"));
            }
        if (Property(row, "capabilities") is { ValueKind: JsonValueKind.Object } capabilities)
            details.AddRange(capabilities.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.True).Select(p => p.Name));
        return string.Join(", ", details);
    }
}
