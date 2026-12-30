using System.Text.Json;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionRequests;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers;

internal sealed class WaibeeDecisions(IHttpClientFactory clients, IProviderCredentials credentials, WaibeeProvider owner)
    : DirectSystemOneProvider(clients, credentials, WaibeeProvider.Id)
{
    protected override string DecisionPath => "systemone";
    protected override bool SupportsImages => true;
    protected override bool SupportsBox => true;
    protected override int QuestionLimit => int.MaxValue;
    protected override int ChoiceLimit(string model) => int.MaxValue;
    protected override int MinimumChoices => 1;
    protected override int MinimumScoreLevels => 1;
    protected override int MaximumScoreLevels => int.MaxValue;
    protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
    protected override bool AcceptsOption(JsonProperty option) => option is { Name: "assets" or "plugins", Value.ValueKind: JsonValueKind.Object };

    protected override Task ValidateModelAsync(string model, CancellationToken ct)
        => model.Length > 200 || model == "waibee/auto" || model.StartsWith("waibee/auto:", StringComparison.Ordinal)
            ? throw new ProviderRequestException("Invalid Waibee decision model.") : Task.CompletedTask;

    protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images,
        JsonElement textState, Dictionary<string, object> questions)
    {
        if (state.ValueKind is not (JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array))
            throw new ProviderRequestException("Waibee requires text, object or array state.");
        if (images.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<JsonElement>();
            if (state.ValueKind == JsonValueKind.Array) parts.AddRange(state.EnumerateArray());
            else if (state.ValueKind != JsonValueKind.String || state.GetString() != "") parts.Add(state);
            foreach (var image in images.EnumerateArray())
                parts.Add(JsonSerializer.SerializeToElement(new { type = "image_url", image_url = new { url = image } }, WireJson));
            state = JsonSerializer.SerializeToElement(parts, WireJson);
        }
        var fields = new Dictionary<string, object> { ["model"] = request.Model, ["questions"] = questions, ["state"] = state };
        foreach (var option in Options(request, ProviderId))
            if (AcceptsOption(option)) fields.Add(option.Name, option.Value);
        return JsonSerializer.SerializeToElement(fields, WireJson);
    }

    protected override DecisionAnswer ReadAnswer(DecisionQuestion question, JsonElement answer)
    {
        if (String(answer, "type") == "refusal") return new DecisionRefusalAnswer();
        if (question is not DecisionBoxQuestion) return base.ReadAnswer(question, answer);
        if (String(answer, "type") != "box") throw new JsonException("Expected Waibee bounding box.");
        var box = Property(answer, "box");
        var edges = new DecisionBox { Top = Probability(Property(box, "top")), Bottom = Probability(Property(box, "bottom")),
            Left = Probability(Property(box, "left")), Right = Probability(Property(box, "right")) };
        if (edges.Top > edges.Bottom || edges.Left > edges.Right) throw new JsonException("Invalid Waibee bounding box.");
        return new DecisionBoxAnswer { Box = edges };
    }

    protected override Task<decimal?> DecisionCostAsync(HttpClient client, string model, JsonElement usage, CancellationToken ct)
        => owner.EstimateAsync(model, usage, "decision", ct);
}
