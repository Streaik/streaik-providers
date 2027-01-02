using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MorseRegistration
{
    public static IServiceCollection AddMorse(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MorseProvider.Id, "https://inference.trymorse.ai/v1/");
        InferenceResponseHeaders.Register(services, MorseProvider.Id, MorseProvider.CostHeader, "x-request-id", "request-id",
            "x-tier", "x-privacy-veil", "x-morse-receipt-id", "x-model-successor", "x-output-limited",
            "x-dropped-parameters", "x-fallback-used", "x-morse-fallback-from");
        return services.AddProvider<MorseProvider>(MorseProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class MorseProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : StatelessTextRouterProvider(clients, credentials, Id)
{
    internal const string Id = "morse";
    internal const string CostHeader = "x-morse-cost";
    protected override bool RequestStreamUsage => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        // Never retry a restricted or empty key-specific listing as anonymous.
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models",
            string.IsNullOrWhiteSpace(ConfiguredApiKey()) ? _ => { } : ChatAuth(), ct);
        var aliases = Array(Property(catalog, "aliases")).ToLookup(alias => String(alias, "model"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(catalog, "data")))
        {
            if (String(row, "type") != "chat" || String(row, "id") is not { Length: > 0 } model) continue;
            var tiers = Array(Property(row, "tiers")).Where(t => String(t, "tier") is "anon" or "private" or "tee").ToArray();
            if (tiers.Length == 0 || !seen.Add(model)) continue;
            yield return DescribeModel(row, model, tiers, false);
            foreach (var alias in aliases[model])
            {
                if (String(alias, "name") is not { Length: > 0 } name) continue;
                var match = tiers.FirstOrDefault(t => String(t, "tier") == String(alias, "tier"));
                if (match.ValueKind == JsonValueKind.Object && seen.Add(name))
                    yield return DescribeModel(row, name, [match], true);
            }
        }
    }

    private Model DescribeModel(JsonElement row, string model, JsonElement[] tiers, bool alias)
    {
        var label = String(row, "label") ?? String(row, "id");
        var tier = tiers[0];
        return new Model
        {
            Id = model, OwnedBy = Id, Type = "language", Created = ProviderModelJson.ReadCreated(row),
            Name = alias ? $"{label} ({String(tier, "tier")})" : label ?? model,
            ContextWindow = alias ? Count(tier, "context_tokens") ?? ReadContextWindow(row) : ReadContextWindow(row),
            MaxTokens = alias ? ReadMaxTokens(tier) ?? ReadMaxTokens(row) : ReadMaxTokens(row),
            Description = string.Join("; ", tiers.Select(TierDescription)),
            // A canonical ID with multiple tiers has no single price. Rates are not receipts.
            Pricing = tiers.Length == 1 ? TierPrice(tier) : null
        };
    }

    private static ModelPricing? TierPrice(JsonElement tier)
    {
        var price = ProviderPrices.ReadPair(Property(tier, "price"), "prompt_micros_per_mtok", "completion_micros_per_mtok");
        if (price is null) return null;
        const decimal microsPerMillion = 1_000_000_000_000m;
        return new() { Input = price.Input / microsPerMillion, Output = price.Output / microsPerMillion };
    }

    private static string TierDescription(JsonElement tier)
    {
        var parts = new List<string> { String(tier, "tier")! };
        if (Count(tier, "context_tokens") is { } context) parts.Add($"{context} context");
        if (Count(tier, "max_output_tokens") is { } output) parts.Add($"{output} output");
        if (TierPrice(tier) is { } price)
            parts.Add(FormattableString.Invariant($"${price.Input * 1_000_000m:G29}/${price.Output * 1_000_000m:G29} per 1M input/output"));
        return string.Join(", ", parts);
    }

    protected override JsonElement MessageReceipt(JsonElement delta) => delta;

    protected override Task<Receipt> TextReceiptAsync(HttpResponseMessage response, JsonElement raw, string path,
        bool stream, JsonElement counts, CancellationToken ct)
    {
        var result = !stream ? raw : path switch
        {
            "responses" => Property(raw, "response"),
            "messages" => counts,
            _ => raw
        };
        var amount = ReportedProviderCost.Amount(Property(Property(result, "usage"), "cost"));
        if (!stream) amount ??= HeaderCost(response, CostHeader);
        var evidence = new JsonObject();
        if (Property(result, "privacy_veil") is { ValueKind: JsonValueKind.Object } report)
            evidence["privacy_veil"] = Copy(report);
        return Task.FromResult(new Receipt(amount, default, evidence));
    }
}
