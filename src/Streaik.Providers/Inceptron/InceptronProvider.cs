using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Inceptron;

public static class InceptronRegistration
{
    public static IServiceCollection AddInceptron(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, InceptronProvider.Id, "https://api.inceptron.io/v1/");
        return services.AddProvider<InceptronProvider>(InceptronProvider.Id);
    }
}

internal sealed class InceptronProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "inceptron";
    protected override bool HasPublicCatalog => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var price = Property(model, "pricing");
        var input = Rate("prompt");
        var output = Rate("completion");
        if (input is null && output is null) return null;
        return new() { Input = input ?? 0, Output = output ?? 0,
            InputCacheRead = Rate("input_cache_reads"), InputCacheWrite = Rate("input_cache_writes") };

        decimal? Rate(string field) => ProviderPrices.TokenPrice(Property(price, field)) is >= 0 and var value ? value : null;
    }
}
