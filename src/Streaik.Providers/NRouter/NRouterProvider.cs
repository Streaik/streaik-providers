using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Native utility operations for hosts. These are not additional Gateway HTTP routes.
public interface INRouterOperations
{
    Task<JsonElement> CapabilitiesAsync(CancellationToken ct);
    Task<JsonElement> GetModelAsync(string model, CancellationToken ct);
    Task<JsonElement> CountTokensAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
}

public static class NRouterRegistration
{
    public static IServiceCollection AddNRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NRouterProvider.Id, "https://api.nrouter.ai/v1/");
        PublicMediaDelivery.AddClient(services, NRouterProvider.Assets);
        services.AddScoped<INRouterOperations>(sp => sp.GetRequiredService<NRouterProvider>());
        InferenceResponseHeaders.Register(services, NRouterProvider.Id, NRouterProvider.ResponseHeaders);
        return services.AddProvider<NRouterProvider>(NRouterProvider.Id, "anthropic-version", "anthropic-beta", "x-nr-host",
            "x-nr-compress", "x-nr-tags", "x-nr-trace", "x-nr-trace-stages", "x-nr-session-id", "x-nr-client-language");
    }
}

internal sealed partial class NRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : EndpointRouterProvider(clients, credentials, Id), INRouterOperations
{
    internal const string Id = "nrouter", Assets = Id + "-assets";
    internal static readonly string[] ResponseHeaders = ["x-nr-request-id", "x-nr-trace-id", "x-nr-routing", "x-nr-intent", "x-nr-model",
        "x-nr-host", "x-nr-attempts", "x-nr-latency-ms", "x-nr-input-tokens", "x-nr-output-tokens", "x-nr-total-tokens",
        "x-nr-cache-read-tokens", "x-nr-cache-write-tokens", "x-nr-compression", "x-nr-model-deprecated", "x-nr-deprecation-notice",
        "x-nr-request-cost", "x-nr-cost-status", "x-nr-funding-source", "x-nr-pot-fallback", "x-nr-byok-fallback",
        "x-nr-response-cache", "x-nr-response-cache-age", "x-nr-limit-source", "x-nr-budget-warning", "x-nr-allowance-reset",
        "x-nr-auth-reason", "x-nr-guardrails"];

    protected override bool SupportsCompletions => true;
    protected override bool RequestStreamUsage => true;
    protected override Offering Describe(JsonElement row)
    {
        var paths = Endpoints(row, "nrouter_endpoints");
        return new(paths.Contains("chat/completions"), paths.Contains("responses"), paths.Contains("messages"), paths.Contains("completions"),
            paths.Contains("images/generations"), paths.Contains("audio/speech"), paths.Contains("audio/transcriptions"),
            paths.Contains("audio/translations"), paths.Contains("decisions"), paths.Contains("embeddings"), paths.Contains("videos"));
    }

    protected override async Task<Offering> ResolveUnlistedAsync(string model, CancellationToken ct)
    {
        const string suffix = "/translate";
        if (model.EndsWith(suffix, StringComparison.Ordinal) && !model[..^suffix.Length].EndsWith(suffix, StringComparison.Ordinal)
            && (await ResolveAsync(model[..^suffix.Length], ct)).Translation)
            return new(false, false, false, Translation: true);
        return await base.ResolveUnlistedAsync(model, ct);
    }

    public async Task<JsonElement> CapabilitiesAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "/capabilities", ChatAuth(), ct);
    }

    public async Task<JsonElement> CountTokensAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, MessagesJson.Default, mediaOptions: true, legacyMetadata: true);
        payload.Remove("stream");
        payload.Remove("max_tokens");
        using var client = CreateClient();
        return (await NativeHttp.PostJsonAsync(client, "messages/count_tokens", payload, ChatAuth(), headers, MessagesJson.Default, ct, errorCode: ErrorCode)).Body;
    }

    internal static decimal? ExactCost(IReadOnlyDictionary<string, string?>? headers)
        => headers?.GetValueOrDefault("x-nr-cost-status") == "exact" && headers.GetValueOrDefault("x-nr-funding-source") != "byok"
            && decimal.TryParse(headers.GetValueOrDefault("x-nr-request-cost"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var amount) && amount >= 0 ? amount : null;

    private static Dictionary<string, string?> Telemetry(HttpResponseMessage response)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ResponseHeaders)
            if (response.Headers.TryGetValues(name, out var values) && values.ToArray() is [var value] && value.Length is > 0 and <= 256
                && (response.RequestMessage?.Headers.Authorization?.Parameter is not { Length: > 0 } key || !value.Contains(key, StringComparison.Ordinal)))
                result[name] = value;
        return result;
    }

    protected override Dictionary<string, string?> EmbeddingHeaders(Dictionary<string, string?> headers)
    {
        var safe = base.EmbeddingHeaders(headers);
        foreach (var name in ResponseHeaders)
            if (headers.GetValueOrDefault(name) is { Length: > 0 and <= 256 } value && !value.Contains(ApiKey(), StringComparison.Ordinal)) safe[name] = value;
        return safe;
    }

    protected override Task<Receipt> TextReceiptAsync(HttpResponseMessage response, JsonElement raw, string path,
        bool stream, JsonElement counts, CancellationToken ct)
    {
        var headers = Telemetry(response);
        var evidence = JsonSerializer.SerializeToNode(headers)!.AsObject();
        var usage = Property(path == "responses" && stream ? Property(raw, "response") : raw, "usage");
        decimal? cost = null;
        if (!stream) cost = ExactCost(headers);
        else if (headers.GetValueOrDefault("x-nr-cost-status") == "pending" && headers.GetValueOrDefault("x-nr-funding-source") != "byok"
            && (path == "chat/completions" || path == "responses" && String(raw, "type") == "response.completed")
            && String(usage, "cost_status") == "exact") cost = ReportedProviderCost.Amount(Property(usage, "cost"));
        if (!stream && path != "messages" && usage.ValueKind != JsonValueKind.Object)
        {
            int? Tokens(string name) => int.TryParse(headers.GetValueOrDefault(name), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
            if (Tokens("x-nr-input-tokens") is { } input && Tokens("x-nr-output-tokens") is { } output
                && Tokens("x-nr-total-tokens") is { } total && (long)input + output == total)
                counts = JsonSerializer.SerializeToElement(new { prompt_tokens = input, completion_tokens = output, total_tokens = total,
                    cache_read_tokens = Tokens("x-nr-cache-read-tokens") }, Json);
        }
        return Task.FromResult(new Receipt(cost, counts, evidence));
    }
}
