using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HackrouterRegistration
{
    public static IServiceCollection AddHackrouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HackrouterProvider.Id, "https://api.hackrouter.ai/v1/");
        InferenceResponseHeaders.Register(services, HackrouterProvider.Id, "x-request-id", "x-ratelimit-limit-requests",
            "x-ratelimit-remaining-requests", "x-ratelimit-reset-requests");
        return services.AddProvider<HackrouterProvider>(HackrouterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class HackrouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : TextRouterProvider(clients, credentials, Id)
{
    internal const string Id = "hackrouter";
    protected override bool HasPublicCatalog => true;
    protected override Offering Describe(JsonElement row)
    {
        var endpoints = Strings(row, "endpoints");
        return new(endpoints.Contains("openai_chat"), endpoints.Contains("openai_responses"), endpoints.Contains("anthropic_messages"));
    }

    protected override string ReadModelDescription(JsonElement row)
    {
        var details = Strings(row, "endpoints").ToList();
        var prices = Property(row, "prices");
        foreach (var name in new[] { "cache_write_5m_tokens", "cache_write_1h_tokens" })
            if (ReportedProviderCost.Amount(Property(prices, name)) is { } rate)
                details.Add(FormattableString.Invariant($"{name}: ${rate}/M"));
        return string.Join(", ", details);
    }

    protected override ModelPricing? Pricing(JsonElement row)
    {
        var prices = Property(row, "prices");
        decimal? Rate(string name) => ReportedProviderCost.Amount(Property(prices, name)) / 1_000_000m;
        var shortWrite = Rate("cache_write_5m_tokens");
        return Rate("input_tokens") is { } input && Rate("output_tokens") is { } output
            ? new() { Input = input, Output = output, InputCacheRead = Rate("cache_read_tokens"),
                InputCacheWrite = shortWrite == Rate("cache_write_1h_tokens") ? shortWrite : null } : null;
    }
}
