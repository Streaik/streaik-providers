using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AuroraRegistration
{
    public static IServiceCollection AddAurora(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AuroraProvider.Id, (sp, client) =>
        {
            client.BaseAddress = sp.GetService<IConfiguration>()?["Providers:aurora:Region"]?.ToLowerInvariant() switch
            {
                null or "" or "global" => new Uri("https://ai.aur.lu/v1/"),
                "eu" => new Uri("https://eu.ai.aur.lu/v1/"),
                _ => throw new InvalidOperationException("Aurora region must be eu or global.")
            };
        });
        InferenceResponseHeaders.Register(services, AuroraProvider.Id, AuroraProvider.Resolved);
        return services.AddProvider<AuroraProvider>(AuroraProvider.Id);
    }
}

internal sealed class AuroraProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : RouterChatTransport(clients, credentials, Id)
{
    internal const string Id = "aurora", Resolved = "X-Aurora-Resolved-Model";
    protected override bool HasPublicCatalog => true;
    protected override bool AnonymousDiscovery => string.IsNullOrWhiteSpace(ConfiguredApiKey());
    protected override int? ReadMaxTokens(JsonElement model) => base.ReadMaxTokens(model) is > 0 and var max ? max : null;
    protected override bool SupportsCompletions => true;
    protected override bool RequestStreamUsage => true;
    protected override Offering Describe(JsonElement row) => new(true, false, false, Completions: true);
    protected override IEnumerable<string> ModelIds(JsonElement row, string model)
        => Strings(row, "aliases").Where(alias => !string.IsNullOrWhiteSpace(alias)).Prepend(model);

    protected override ModelPricing? Pricing(JsonElement row)
    {
        var prices = Property(row, "pricing");
        decimal? Rate(string name) => ReportedProviderCost.Amount(Property(prices, name));
        return Rate("prompt") is { } prompt && Rate("completion") is { } completion && Rate("input_cache_read") is { } cache
            ? new() { Input = prompt, Output = completion, InputCacheRead = cache } : null;
    }

    internal async Task<JsonElement> GetModelAsync(string model, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, ModelPath(model),
            AnonymousDiscovery ? _ => { } : ChatAuth(), ct);
    }

    protected override async Task<Receipt> TextReceiptAsync(HttpResponseMessage response, JsonElement raw, string path,
        bool stream, JsonElement counts, CancellationToken ct)
    {
        var evidence = new JsonObject();
        var model = String(raw, "model");
        if (response.Headers.TryGetValues(Resolved, out var values) && values.ToArray() is [var resolved]
            && !string.IsNullOrWhiteSpace(resolved) && !resolved.Contains(ApiKey(), StringComparison.Ordinal))
            evidence["resolved_model"] = model = resolved;
        var usage = Property(raw, "usage");
        var cost = model is not null && usage.ValueKind == JsonValueKind.Object ? await CostAsync(model, usage, ct) : null;
        return new(cost, default, evidence);
    }

    private async Task<decimal?> CostAsync(string model, JsonElement usage, CancellationToken ct)
    {
        static long? Count(JsonElement token) => token.ValueKind == JsonValueKind.Number && token.TryGetInt64(out var n) && n >= 0 ? n : null;
        var details = Property(usage, "prompt_tokens_details");
        var cache = Property(details, "cached_tokens");
        var cached = cache.ValueKind == JsonValueKind.Undefined ? 0 : Count(cache);
        if (Count(Property(usage, "prompt_tokens")) is not { } prompt || Count(Property(usage, "completion_tokens")) is not { } output
            || details.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object) || cached is null || cached > prompt) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var row = await GetModelAsync(model, limit.Token);
            if (String(row, "id") != model || Pricing(row) is not { } rates) return null;
            if (Property(row, "pricing").EnumerateObject().Any(p => p.Name is not ("prompt" or "completion" or "input_cache_read")
                && ReportedProviderCost.Amount(p.Value) != 0)) return null;
            return (prompt - cached) * rates.Input + cached * rates.InputCacheRead + output * rates.Output;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or UpstreamHttpException or JsonException or IOException or OverflowException or ProviderRequestException)
        { return null; } // Optional price discovery must not invalidate an otherwise successful completion.
    }
}
