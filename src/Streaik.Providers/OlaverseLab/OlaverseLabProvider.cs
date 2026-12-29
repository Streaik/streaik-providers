using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class OlaverseLabRegistration
{
    public static IServiceCollection AddOlaverseLab(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OlaverseLabProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.olaverselab.com/v1/");
            client.Timeout = TimeSpan.FromMinutes(2);
        });
        return services.AddProvider<OlaverseLabProvider>(OlaverseLabProvider.Id);
    }
}

internal sealed partial class OlaverseLabProvider : CompatibleChatProvider, INativeChatOptionsProvider, IDecisionsProvider
{
    internal const string Id = "olaverselab";
    internal HostedSystemOneProvider DecisionAdapter { get; }
    private Task<JsonElement>? snapshot;

    public OlaverseLabProvider(IHttpClientFactory clients, IProviderCredentials credentials) : base(clients, credentials, Id)
        => DecisionAdapter = new DecisionsAdapter(clients, credentials, this);

    protected override bool AcceptChatOptionEnvelopes => true;
    protected override bool HasPublicCatalog => true;

    protected override Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct) => snapshot ??= PublicModelsAsync(ct);

    private async Task<JsonElement> PublicModelsAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", h => h.Accept.ParseAdd("application/json"), ct);
    }

    protected override bool IsModelAvailable(JsonElement model) => String(model, "status") == "available";

    protected override IEnumerable<string?> ReadModelTypes(JsonElement model)
    {
        if (Property(model, "chat_completions").ValueKind == JsonValueKind.True) yield return "language";
        if (String(model, "endpoint") == "/v1/decide") yield return "decision";
        if (String(model, "endpoint") == "/v1/speech") yield return "speech";
    }

    protected override string? ReadModelDescription(JsonElement model)
    {
        if (Property(model, "voices") is not { ValueKind: JsonValueKind.Object } voices) return base.ReadModelDescription(model);
        return string.Join("; ", voices.EnumerateObject().Select(group =>
            $"{group.Name}: {string.Join(", ", Array(group.Value).Select(voice => voice.ToString()))}"));
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        // input/output are per million. prompt/completion already use the catalog's per-token units.
        return String(model, "billing_unit") == "token" && String(pricing, "unit") == "token"
            ? ProviderPrices.ReadPair(pricing, "prompt", "completion") : null;
    }

    private static string BareId(string model) => model.StartsWith("olaverse/", StringComparison.OrdinalIgnoreCase) ? model[9..] : model;

    private async Task<decimal?> CostAsync(string model, string endpoint, JsonElement usage, CancellationToken ct)
    {
        if (usage.ValueKind != JsonValueKind.Object) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var catalog = await FetchModelsAsync("", timeout.Token);
            var row = Array(Property(catalog, "data")).FirstOrDefault(item => IsModelAvailable(item) && String(item, "endpoint") == endpoint
                && string.Equals(String(item, "id"), BareId(model), StringComparison.OrdinalIgnoreCase));
            if (endpoint == "/v1/decide" && Pricing(row) is { Output: 0 } rates && Count(usage, "input_tokens") is { } tokens)
                return tokens * rates.Input;
            var price = Property(row, "pricing");
            if (endpoint == "/v1/speech" && String(row, "billing_unit") == "character" && String(price, "unit") == "character"
                && Count(usage, "characters") is { } characters && Count(price, "per") is > 0 and var per
                && ReportedProviderCost.Amount(Property(price, "price")) is { } amount)
                return characters * amount / per;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or OperationCanceledException or OverflowException)
        {
            // Failure to obtain a rate must not invalidate an already completed generation.
        }
        return null;
    }

    private static long? Count(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } n
        && n.TryGetInt64(out var count) && count >= 0 ? count : null;

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);

    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);

    private sealed class DecisionsAdapter(IHttpClientFactory clients, IProviderCredentials credentials, OlaverseLabProvider owner)
        : HostedSystemOneProvider(clients, credentials, Id)
    {
        protected override string ModelsPath => "models";
        protected override string ModelsField => "data";
        protected override Model? DescribeModel(JsonElement row) => null; // Shared listing on the owning provider.
        protected override string DecisionPath => "systemone";
        protected override bool SupportsImages => true;
        protected override bool RequiresInstructions => false;
        protected override int QuestionLimit => 64;
        protected override int MinimumChoices => 1;
        protected override int MinimumScoreLevels => 1;
        protected override int MaximumScoreLevels => 26;
        protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
        protected override bool AcceptsOption(JsonProperty option) => option is { Name: "assets", Value.ValueKind: JsonValueKind.Object };

        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
            Dictionary<string, object> questions)
        {
            var fields = new Dictionary<string, object> { ["model"] = request.Model, ["state"] = state, ["questions"] = questions };
            var count = 0;
            if (images.ValueKind == JsonValueKind.Array)
            {
                count = images.GetArrayLength();
                if (images.EnumerateArray().Any(image => image.ValueKind != JsonValueKind.String
                    || image.GetString()!.Contains("://", StringComparison.Ordinal)))
                    throw new ProviderRequestException("Olaverse requires inline decision images.");
                fields["images"] = images;
            }
            foreach (var option in DecisionRequests.Options(request, Id).Where(p => p.Name == "assets"))
            {
                count += option.Value.EnumerateObject().Count();
                fields["assets"] = option.Value;
            }
            if (count > 16) throw new ProviderRequestException("Olaverse accepts at most 16 images and assets combined.");
            return JsonSerializer.SerializeToElement(fields, WireJson);
        }

        protected override Task<decimal?> DecisionCostAsync(HttpClient client, string model, JsonElement usage, CancellationToken ct)
            => owner.CostAsync(model, "/v1/decide", usage, ct);
    }
}
