using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HyperbolicProviderRegistration
{
    public static IServiceCollection AddHyperbolic(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HyperbolicProvider.Id, "https://api.hyperbolic.ai/inference/v1/");
        return services.AddProvider<HyperbolicProvider>(HyperbolicProvider.Id);
    }
}

internal sealed partial class HyperbolicProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "hyperbolic";

    protected override ModelPricing? Pricing(JsonElement model)
        => ProviderPrices.TokenPrice(Property(model, "input_price")) is >= 0 and var input
            && ProviderPrices.TokenPrice(Property(model, "output_price")) is >= 0 and var output
                ? new() { Input = input / 1_000_000m, Output = output / 1_000_000m } : null;
}
