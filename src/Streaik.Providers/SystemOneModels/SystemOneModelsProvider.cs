using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionRequests;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers.SystemOneModels;

public static class SystemOneModelsProviderRegistration
{
    public static IServiceCollection AddSystemOneModels(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SystemOneModelsProvider.Id, "https://api.systemonemodels.ai/");
        return services.AddProvider<SystemOneModelsProvider>(SystemOneModelsProvider.Id);
    }
}

internal sealed class SystemOneModelsProvider(IHttpClientFactory clients, IProviderCredentials credentials) : HostedSystemOneProvider(clients, credentials, Id)
{
    internal const string Id = "systemonemodels";
    protected override string ModelsPath => "v1/systemone/models";
    protected override string ModelsField => "data";
    protected override int ChoiceLimit(string model) => 20;
    protected override bool ValidQuestionId(string value) => value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');

    protected override Model? DescribeModel(JsonElement row)
        => String(row, "id") is { Length: > 0 } model && String(row, "state") is "ready" or "available"
            ? new() { Id = model, Name = String(row, "name") ?? model, Description = String(row, "summary"), Type = "decision" } : null;

    protected override bool AcceptsOption(JsonProperty option) => option is { Name: "checkpoint", Value.ValueKind: JsonValueKind.String }
        && !string.IsNullOrWhiteSpace(option.Value.GetString());

    protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
        Dictionary<string, object> questions)
    {
        var text = state.ValueKind == JsonValueKind.String ? state.GetString()! : JsonSerializer.Serialize(state, WireJson);
        if (text.EnumerateRunes().Count() > 8_000) throw new ProviderRequestException("System One Models state cannot exceed 8,000 characters.", 413);
        var body = new Dictionary<string, object> { ["model"] = request.Model, ["state"] = state, ["questions"] = questions };
        foreach (var option in Options(request, Id)) body[option.Name] = option.Value;
        return JsonSerializer.SerializeToElement(body, WireJson);
    }

    protected override string? ResponseId(JsonElement body, Dictionary<string, string?> headers) => headers.GetValueOrDefault("X-Request-Id");

    protected override bool AdditionalResponseHeader(string name) => name.ToLowerInvariant() is "x-quota-limit" or "x-quota-remaining" or "x-quota-reset";

    protected override Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(HttpClient client, JsonElement payload,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => NativeHttp.PostJsonAsync(client, DecisionPath, payload, NativeHttp.Bearer(key), headers, WireJson, ct,
            errorText: body => String(body, "detail"), errorCode: body => String(body, "code"));

    protected override async Task<decimal?> DecisionCostAsync(HttpClient client, string model, JsonElement usage, CancellationToken ct)
    {
        if (Property(usage, "billed_tokens") is not { ValueKind: JsonValueKind.Number } meter || !meter.TryGetInt64(out var tokens) || tokens < 0)
            return null;
        if (tokens == 0) return 0m; // A reported zero is a free CPU answer; a missing meter is unknown.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            foreach (var row in await ReadCatalogAsync(client, timeout.Token))
                if (String(row, "id") == model && Property(row, "price_per_million_tokens") is { ValueKind: JsonValueKind.Number } price
                    && price.TryGetDecimal(out var rate) && rate >= 0)
                    // This is the documented list-rate cost, not the account's actual debit or plan allowance.
                    return decimal.Ceiling(tokens * rate) / 1_000_000m;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException or OverflowException) { }
        return null;
    }
}
