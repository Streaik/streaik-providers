using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LowRouterRegistration
{
    public static IServiceCollection AddLowRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LowRouterProvider.Id, "https://api.lowrouter.ai/v1/");
        InferenceResponseHeaders.Register(services, LowRouterProvider.Id, "x-request-id", "x-lowrouter-budget-step", "x-lowrouter-policy-reroute");
        return services.AddProvider<LowRouterProvider>(LowRouterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class LowRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : EndpointRouterProvider(clients, credentials, Id)
{
    internal const string Id = "lowrouter";

    protected override Offering Describe(JsonElement row)
    {
        var paths = Endpoints(row, "endpoints");
        var embedding = String(row, "modality") == "embedding";
        return new(!embedding && paths.Contains("chat/completions"), !embedding && paths.Contains("responses"),
            !embedding && paths.Contains("messages"), Embedding: paths.Contains("embeddings"));
    }

    protected override IEnumerable<string> ModelIds(JsonElement row, string model)
    {
        yield return model;
        foreach (var region in Array(Property(row, "regions")))
        {
            if (String(region, "id") is not { Length: > 0 } id) continue;
            if (id.Contains('/')) yield return id;
            else if (!model.StartsWith("auto/", StringComparison.Ordinal) && model.Count(c => c == '/') == 2)
                yield return $"{model}/{id}";
        }
    }

    protected override JsonElement MessageReceipt(JsonElement delta) => Property(delta, "lowrouter_metadata");

    protected override Dictionary<string, string?> EmbeddingHeaders(Dictionary<string, string?> headers)
    {
        var safe = base.EmbeddingHeaders(headers);
        if (headers.TryGetValue("x-litellm-response-cost", out var value) && HeaderAmount(value) is not null)
            safe["x-litellm-response-cost"] = value;
        return safe;
    }

    private static decimal? HeaderAmount(string? value) => decimal.TryParse(value, System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture, out var amount) && amount >= 0 ? amount : null;

    // The native debit stays on the receipt. Only the provider's separately documented USD amount
    // can go into the gateway's USD meter. Never request FX or derive a charge from the balance.
    internal static decimal? Meter(JsonElement usage, string? header)
        => HeaderAmount(header) ?? (String(usage, "currency") == "USD" ? ReportedProviderCost.Amount(Property(usage, "cost")) : null);

    protected override Task<Receipt> TextReceiptAsync(HttpResponseMessage response, JsonElement raw, string path,
        bool stream, JsonElement counts, CancellationToken ct)
    {
        var body = path == "responses" && stream ? Property(raw, "response") : raw;
        var receipt = path == "messages" && stream ? counts : Property(body, "lowrouter_metadata");
        if (receipt.ValueKind != JsonValueKind.Object) receipt = Property(raw, "lowrouter_metadata");
        var usage = path == "messages" ? receipt : Property(body, "usage");
        var evidence = new JsonObject();
        if (receipt.ValueKind == JsonValueKind.Object) evidence["lowrouter_metadata"] = Copy(receipt);
        if (ReportedProviderCost.Amount(Property(usage, "cost")) is { } debit) evidence["cost"] = debit;
        if (String(body, "model") is { } served) evidence["model"] = served;
        if (path != "messages" && usage.ValueKind == JsonValueKind.Object) evidence["usage"] = Copy(usage);
        var header = !stream && response.Headers.TryGetValues("x-litellm-response-cost", out var values) && values.ToArray() is [var value] ? value : null;
        return Task.FromResult(new Receipt(Meter(usage, header), default, evidence));
    }
}
