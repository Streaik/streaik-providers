using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.MatterAI;

public static class MatterAIProviderRegistration
{
    public static IServiceCollection AddMatterAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MatterAIProvider.Id, "https://api2.matterai.so/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, MatterAIProvider.CatalogClient, "https://api.matterai.so/v1/");
        return services.AddProvider<MatterAIProvider>(MatterAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class MatterAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true)
{
    internal const string Id = "matterai";
    internal const string CatalogClient = "matterai-catalog";

    protected override string ChatEndpointPath => "web/chat/completions";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var catalog = CreateClient(CatalogClient);
        var raw = await NativeHttp.GetAsync<JsonElement>(catalog, "models", static _ => { }, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(raw, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model || Property(item, "active").ValueKind == JsonValueKind.False || !seen.Add(model)) continue;
            var prices = Property(item, "pricing");
            var input = ProviderPrices.TokenPrice(Property(prices, "prompt"));
            var output = ProviderPrices.TokenPrice(Property(prices, "completion"));
            yield return new()
            {
                Id = model, Name = String(item, "name") ?? model, OwnedBy = String(item, "owned_by") ?? Id,
                Type = String(item, "type") ?? "language", Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = ProviderModelJson.ReadInt32(item, "context_length"), MaxTokens = ProviderModelJson.ReadInt32(item, "max_output_length"),
                Pricing = input is > 0 || output is > 0 ? new() { Input = input is >= 0 ? input.Value : 0, Output = output is >= 0 ? output.Value : 0 } : null
            };
        }
    }
}
