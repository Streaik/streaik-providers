using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.LLMStats;

public static class LLMStatsRegistration
{
    public static IServiceCollection AddLLMStats(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LLMStatsProvider.Id, "https://gateway.llm-stats.com/v1/");
        return services.AddProvider<LLMStatsProvider>(LLMStatsProvider.Id);
    }
}

internal sealed class LLMStatsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "llmstats";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        // The catalog endpoint, unlike inference, does not require credentials.
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        var rows = root.ValueKind == JsonValueKind.Array ? root : Property(root, "data");
        if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Missing LLMStats models array.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            if (String(row, "id") is not { } id || string.IsNullOrWhiteSpace(id) || !seen.Add(id)
                || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            yield return new()
            {
                Id = id, Type = "language", Name = String(row, "display_name") ?? id,
                OwnedBy = String(row, "organization_name") ?? String(row, "owned_by") ?? "LLMStats",
                Description = String(row, "description"), ContextWindow = ReadContextWindow(row),
                Created = ProviderModelJson.ReadCreated(row), Pricing = ReadPricing(row)
            };
        }
    }

    private static ModelPricing? ReadPricing(JsonElement row)
        => ProviderPrices.ReadPair(row, "input_price", "output_price") is { } price
            ? new() { Input = price.Input / 1_000_000m, Output = price.Output / 1_000_000m } : null;
}
