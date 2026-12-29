using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ExperientialLabsProvider : IDecisionsProvider
{
    private readonly SystemOneDecisions systemOne = new(clients, credentials);

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => systemOne.DecideAsync(request, headers, ct);

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await DecideNativeAsync(request, headers, ct)).Deserialize<OpenAIDecisionResponse>(Json)
            ?? throw new JsonException("Missing Experiential Labs decision response.");

    internal async Task<JsonElement> DecideNativeAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideNativeAsync(client, "decisions", key, request, headers, ct, normalize: body =>
        {
            var safe = NativeMediaOptions.SafeResult(body, key);
            var usage = Property(safe, "usage");
            if (Property(usage, "total_tokens").ValueKind != JsonValueKind.Undefined) return safe;
            var normalized = ToObject(safe);
            if (normalized["usage"] is System.Text.Json.Nodes.JsonObject fields)
                fields["total_tokens"] = checked(DecisionResults.Integer(usage, "input_tokens") + DecisionResults.Integer(usage, "output_tokens"));
            return JsonSerializer.SerializeToElement(normalized, Json);
        });
    }

    private sealed class SystemOneDecisions(IHttpClientFactory clients, IProviderCredentials credentials) : SystemOneDecisionProvider(clients, credentials, Id)
    {
        protected override bool DirectResult => true;
        protected override string DecisionPath => "systemone";
        protected override Task ValidateModelAsync(string model, CancellationToken ct) => Task.CompletedTask;
        protected override Task<decimal?> DecisionCostAsync(HttpClient client, string model, JsonElement usage, CancellationToken ct)
            => Task.FromResult(UsageCost(usage));

        protected override double ReadNoul(JsonElement answer) => Property(answer, "noul") switch
        {
            { ValueKind: JsonValueKind.String } when String(answer, "noul") == "true" => 1,
            { ValueKind: JsonValueKind.String } when String(answer, "noul") == "false" => 0,
            _ => base.ReadNoul(answer)
        };

        protected override (JsonElement State, JsonElement Images, JsonElement TextState) MapState(DecisionRequest request)
        {
            var state = DecisionRequests.State(request);
            return (state, default, state);
        }

        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
            Dictionary<string, object> questions)
        {
            var fields = DecisionRequests.Options(request, Id).ToDictionary(field => field.Name, field => field.Value, StringComparer.OrdinalIgnoreCase);
            NativeMediaOptions.Set(fields, "model", request.Model);
            fields["state"] = state;
            NativeMediaOptions.Set(fields, "questions", questions);
            return JsonSerializer.SerializeToElement(fields, Json);
        }
    }
}
