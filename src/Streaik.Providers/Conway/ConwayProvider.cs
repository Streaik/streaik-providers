using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ConwayRegistration
{
    public static IServiceCollection AddConway(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ConwayProvider.Id, "https://inference.conway.tech/v1/");
        return services.AddProvider<ConwayProvider>(ConwayProvider.Id);
    }
}

internal sealed class ConwayProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "conway";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var root = await FetchModelsAsync(key, ct);
        var rows = Property(root, "data");
        if (rows.ValueKind != JsonValueKind.Array) rows = Property(root, "models");
        if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Conway models array.");
        foreach (var row in rows.EnumerateArray())
        {
            if (String(row, "id") is not { } id || string.IsNullOrWhiteSpace(id)
                || Property(row, "available").ValueKind == JsonValueKind.False) continue;
            var tags = new List<string>();
            if (Property(row, "supports_tools").ValueKind == JsonValueKind.True) tags.Add("tools");
            if (Property(row, "supports_vision").ValueKind == JsonValueKind.True) tags.Add("vision");
            yield return new Model
            {
                Id = id, Name = String(row, "display_name") ?? String(row, "name") ?? id,
                Type = "language", OwnedBy = String(row, "provider") ?? String(row, "owned_by") ?? Id,
                Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row),
                ContextWindow = ReadInt(row, "context_window"), MaxTokens = ReadInt(row, "max_tokens"),
                Tags = tags.Count == 0 ? null : tags, Pricing = Pricing(row)
            };
        }
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        var input = Price(pricing, "input");
        var output = Price(pricing, "output");
        return input is null && output is null ? null : new() { Input = input ?? 0m, Output = output ?? 0m };
    }

    private static int? ReadInt(JsonElement row, string name)
        => Property(row, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static decimal? Price(JsonElement pricing, string direction)
    {
        if ((ProviderPrices.TokenPrice(Property(pricing, direction + "_per_million"))
            ?? ProviderPrices.TokenPrice(Property(pricing, direction + "_per_1m_tokens_usd"))) is { } million) return million / 1_000_000m;
        return ProviderPrices.TokenPrice(Property(pricing, direction + "_per_1k")) / 1_000m;
    }
}
