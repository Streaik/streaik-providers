using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionRequests;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers;

internal sealed partial class NRouterProvider : IDecisionsProvider
{
    private readonly DecisionsAdapter decisions = new(clients, credentials);

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);

    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);

    private sealed class DecisionsAdapter(IHttpClientFactory factory, IProviderCredentials keys) : SystemOneDecisionProvider(factory, keys, Id)
    {
        protected override bool DirectResult => true;
        protected override bool ForwardDirectHeaders => true;
        protected override string DecisionPath => "decisions";
        protected override int QuestionLimit => 1000;
        protected override bool IsNoulOnly(string model) => false;
        protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
        protected override Task ValidateModelAsync(string model, CancellationToken ct) => Task.CompletedTask;
        protected override bool AdditionalResponseHeader(string name) => ResponseHeaders.Contains(name, StringComparer.OrdinalIgnoreCase);
        protected override decimal? HeaderCost(Dictionary<string, string?> headers) => ExactCost(headers);
        protected override double ReadNoul(JsonElement answer) => Probability(Property(answer, "probability"));
        protected override string ChoiceDescription(OpenAIDecisionChoiceValue value, string? description)
        {
            var label = value.Value.ValueKind == JsonValueKind.String ? value.Value.GetString()! : value.Value.GetRawText();
            return string.IsNullOrWhiteSpace(description) ? label : $"{label}: {description}";
        }

        protected override void MapOpenAIOptions(OpenAIDecisionRequest request, DecisionRequest mapped)
        {
            var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
            foreach (var key in new[] { "model", "input", "questions" }) fields.Remove(key);
            mapped.ProviderOptions = new() { [Id] = JsonSerializer.SerializeToElement(fields, Json) };
        }

        protected override JsonElement MapOpenAIState(JsonElement input)
        {
            if (input.ValueKind == JsonValueKind.String) return input;
            if (MediaHttp.Array(input).ToArray() is [var message] && String(message, "role") == "user")
            {
                var content = Property(message, "content");
                if (content.ValueKind == JsonValueKind.String) return content;
                if (MediaHttp.Array(content).ToArray() is [var part] && String(part, "type") == "input_text") return Property(part, "text");
            }
            throw new ProviderRequestException("nRouter decisions require text or structured state, not multimodal content.", 422);
        }

        protected override (JsonElement State, JsonElement Images, JsonElement TextState) MapState(DecisionRequest request)
        {
            var state = request.State switch
            {
                [DecisionTextPart text] => JsonSerializer.SerializeToElement(PartText(text)),
                [DecisionJsonPart json] when json.Value.ValueKind is JsonValueKind.String or JsonValueKind.Object => json.Value,
                _ => throw new ProviderRequestException("nRouter decisions require a single text or JSON object state.", 422)
            };
            return (state, default, state);
        }

        protected override Dictionary<string, object> BuildQuestions(DecisionRequest request, JsonElement state)
        {
            var questions = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (name, question) in request.Questions)
            {
                if (question.Instructions?.Value is not { ValueKind: JsonValueKind.String } instructions || string.IsNullOrWhiteSpace(instructions.GetString()))
                    throw new ProviderRequestException("nRouter decisions require text instructions.", 422);
                questions.Add(name, question switch
                {
                    DecisionBooleanQuestion { Criteria: null } => new { type = "noul", instructions },
                    DecisionChoiceQuestion choice => new { type = "choice", instructions, criteria = Labels(choice).Keys.ToArray() },
                    _ => throw new ProviderRequestException("Only nRouter noul without criteria and choice questions are supported.", 422)
                });
            }
            return questions;
        }

        // The native wire uses labels, whereas the SDK keys and OpenAI typed values are separate identities.
        private static Dictionary<string, string> Labels(DecisionChoiceQuestion choice)
        {
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, description) in choice.Criteria)
            {
                var label = description is null ? key : description.Value.ValueKind == JsonValueKind.String ? description.Value.GetString() : null;
                if (string.IsNullOrWhiteSpace(label) || !labels.TryAdd(label, key))
                    throw new ProviderRequestException("nRouter choices require distinct, nonempty text labels.", 422);
            }
            return labels;
        }

        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
            Dictionary<string, object> questions)
        {
            var body = new Dictionary<string, object> { ["model"] = request.Model, ["input"] = state, ["questions"] = questions };
            foreach (var field in Options(request, Id))
            {
                if (field.Name is not ("user" or "metadata" or "nrouter_host" or "nrouter_guardrails" or "nrouter_tags"))
                    throw new ProviderRequestException("Unsupported nRouter decision option.");
                body.Add(field.Name, field.Value);
            }
            return JsonSerializer.SerializeToElement(body, Json);
        }

        protected override DecisionAnswer ReadAnswer(DecisionQuestion question, JsonElement answer)
        {
            if (question is not DecisionChoiceQuestion choice) return base.ReadAnswer(question, answer);
            var labels = Labels(choice);
            if (String(answer, "type") != "choice" || String(answer, "choice") is not { } selected || !labels.TryGetValue(selected, out var key)
                || Property(answer, "probabilities") is not { ValueKind: JsonValueKind.Object } probabilities)
                throw new JsonException("Invalid nRouter choice answer.");
            var distribution = Distribution(probabilities.EnumerateObject().Select(pair => (pair.Name, Probability(pair.Value))), labels.Keys);
            return new DecisionChoiceAnswer { Choice = key, Probabilities = distribution.ToDictionary(pair => labels[pair.Key], pair => pair.Value) };
        }
    }
}
