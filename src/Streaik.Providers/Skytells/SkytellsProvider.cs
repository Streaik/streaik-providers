using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SkytellsProviderRegistration
{
    public static IServiceCollection AddSkytells(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SkytellsProvider.Id, "https://api.skytells.ai/v1/");
        return services.AddProvider<SkytellsProvider>(SkytellsProvider.Id);
    }
}

internal sealed class SkytellsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider
{
    internal const string Id = "skytells";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var models = await NativeHttp.GetAsync<JsonElement[]>(client, "models", h => h.Add("x-api-key", key), ct);
        foreach (var item in models)
        {
            var metadata = Property(item, "metadata");
            var model = String(item, "namespace");
            if (string.IsNullOrWhiteSpace(model) || String(item, "status") == "offline"
                || Property(metadata, "openai_compatible").ValueKind != JsonValueKind.True
                || Property(metadata, "async").ValueKind == JsonValueKind.True
                || String(Property(item, "service"), "type") == "prediction_serving") continue;

            var type = String(item, "type") switch
            {
                "text" => "language",
                "embedding" => "embedding",
                _ => null
            };
            if (type is null) continue;
            yield return new Model
            {
                Id = model, Name = String(item, "name")?.Trim() ?? model, Type = type,
                OwnedBy = String(Property(item, "vendor"), "slug") ?? Id,
                Description = String(item, "description")?.Trim(), Pricing = Pricing(item)
            };
        }
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        var unit = String(pricing, "unit");
        if (Property(model, "billable").ValueKind == JsonValueKind.False || String(pricing, "currency") != "USD"
            || unit is not ("million_token" or "token")) return null;

        // Some million-token cards report conflicting per-token criteria. Never infer a scale from the display amount.
        var rates = new Dictionary<string, decimal>();
        foreach (var rule in Array(Property(pricing, "criterias")))
        {
            if (String(rule, "field") != "token_type" || String(rule, "operator") != "==") continue;
            var kind = String(rule, "value");
            if (kind is not ("input" or "output" or "cached_input")) continue;
            if (String(rule, "unit") != unit || ProviderPrices.TokenPrice(Property(rule, "billable_price")) is not (>= 0 and var price)
                || !rates.TryAdd(kind, unit == "million_token" ? price / 1_000_000m : price)) return null;
        }
        return rates.TryGetValue("input", out var input) && rates.TryGetValue("output", out var output)
            ? new() { Input = input, Output = output, InputCacheRead = rates.TryGetValue("cached_input", out var cached) ? cached : null }
            : null;
    }
}
