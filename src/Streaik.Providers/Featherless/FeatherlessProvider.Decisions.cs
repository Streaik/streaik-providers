using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionRequests;
using static Streaik.Providers.MediaHttp;
using JsonOptions = Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class FeatherlessProvider : IDecisionsProvider
{
    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        Validate(request, requiresInstructions: false);
        if (Options(request, Id).Any()) throw new ProviderRequestException("Featherless classifier options are not supported.");
        return ClassifyAsync(request, State(request), false, headers, ct);
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        Validate(request);
        if (request.SafetyIdentifier is not null || request.AdditionalProperties?.Count > 0)
            throw new ProviderRequestException("Featherless classifier does not accept OpenAI request extensions or safety_identifier.");
        if (request.Input.Messages?.Any(message => message.Content.Parts?.Any(part => part is OpenAIDecisionInputImage) == true) == true)
            throw new ProviderRequestException("Featherless classifier messages do not support image parts.");
        var native = new DecisionRequest { Model = request.Model };
        foreach (var (question, index) in request.Questions.Select((value, index) => (value, index)))
        {
            var mapped = question switch
            {
                OpenAIDecisionPredicateQuestion => (DecisionQuestion)new DecisionBooleanQuestion(),
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion
                {
                    Criteria = choice.Choices.Select((option, i) => KeyValuePair.Create(Option(i), (DecisionInput?)new DecisionInput(
                        Describe(option.Value.Value.ValueKind == JsonValueKind.String ? option.Value.Value.GetString()! : option.Value.Value.GetRawText(), option.Description))))
                        .ToDictionary(StringComparer.Ordinal)
                },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion
                {
                    Criteria = score.Levels.Select(level => (DecisionInput?)new DecisionInput(Describe(level.Label, level.Description))).ToArray()
                },
                _ => throw new ProviderRequestException("Unsupported Featherless classifier question.")
            };
            mapped.Instructions = new DecisionInput(question.Instructions);
            native.Questions[Question(index)] = mapped;
        }
        var state = request.Input.Text is { } text ? JsonSerializer.SerializeToElement(text)
            : JsonSerializer.SerializeToElement(request.Input.Messages, JsonOptions.Json);
        var result = await ClassifyAsync(native, state, request.Input.Messages is not null, headers, ct);
        var body = result.ProviderMetadata![Id];
        var (input, output) = DecisionResults.Usage(body);
        var answers = request.Questions.Select((question, index) =>
        {
            var id = Question(index);
            var raw = Property(Property(body, "answers"), id);
            OpenAIDecisionAnswer answer = (question, result.Answers[id]) switch
            {
                (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer boolean) => new OpenAIDecisionPredicateAnswer { Probability = boolean.Probability },
                (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer selected) => new OpenAIDecisionChoiceAnswer
                {
                    Choice = choice.Choices[Enumerable.Range(0, choice.Choices.Count).Single(i => Option(i) == selected.Choice)].Value,
                    Confidence = DecisionResults.Probability(Property(raw, "confidence")),
                    Probabilities = choice.Choices.Select((option, i) => new OpenAIDecisionChoiceProbability
                        { Value = option.Value, Probability = selected.Probabilities![Option(i)] }).ToArray()
                },
                (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer scored) => new OpenAIDecisionScoreAnswer
                {
                    Score = scored.Score / (score.Levels.Count - 1d), Confidence = DecisionResults.Probability(Property(raw, "confidence")),
                    Probabilities = score.Levels.Select((level, i) => new OpenAIDecisionScoreProbability
                        { Label = level.Label, Value = i / (score.Levels.Count - 1d), Probability = scored.Probabilities![Index(i)] }).ToArray()
                },
                _ => throw new JsonException("Unexpected Featherless classifier answer.")
            };
            answer.Name = question.Name;
            return answer;
        }).ToArray();
        return new() { Model = DecisionResults.RequiredModel(body), Answers = answers,
            Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = checked(input + output) },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, JsonOptions.Json) } };
    }

    private async Task<DecisionResponse> ClassifyAsync(DecisionRequest request, JsonElement state, bool messages,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = new JsonObject { ["model"] = request.Model, ["questions"] = NativeQuestions(request.Questions),
            [messages ? "messages" : "state"] = Copy(state) };
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "classifier", payload, ChatAuth(), headers, JsonOptions.Json, ct);
        var model = DecisionResults.RequiredModel(body);
        var (input, output) = DecisionResults.Usage(body);
        var answers = Property(body, "answers");
        if (answers.ValueKind != JsonValueKind.Object || answers.EnumerateObject().Count() != request.Questions.Count)
            throw new JsonException("Featherless classifier answers must cover all questions.");
        var mapped = request.Questions.ToDictionary(entry => entry.Key, entry => Answer(entry.Value, Property(answers, entry.Key)), StringComparer.Ordinal);
        return DecisionResults.Sdk(Id, model, NativeMediaOptions.SafeResult(body, ApiKey()), NativeHttp.SafeResponseMetadataHeaders(upstream), mapped, input, output);
    }

    private static JsonObject NativeQuestions(Dictionary<string, DecisionQuestion> questions)
    {
        var result = new JsonObject();
        foreach (var (id, question) in questions)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id == "__proto__")
                throw new ProviderRequestException("Invalid Featherless classifier question ID.");
            var mapped = new JsonObject { ["type"] = Type(question) };
            if (question.Instructions is { } instructions) mapped["instructions"] = Text(instructions);
            switch (question)
            {
                case DecisionBooleanQuestion { Criteria: not null } boolean:
                    var criteria = new JsonObject();
                    if (boolean.Criteria.True is { } yes) criteria["true"] = Text(yes);
                    if (boolean.Criteria.False is { } no) criteria["false"] = Text(no);
                    mapped["criteria"] = criteria;
                    break;
                case DecisionBooleanQuestion: break;
                case DecisionChoiceQuestion choice when choice.Criteria is { Count: >= 2 and <= 50 }:
                    var options = new JsonObject();
                    foreach (var (label, value) in choice.Criteria) options[label] = value is null ? label : Text(value.Value);
                    mapped["criteria"] = options;
                    break;
                case DecisionScoreQuestion score when score.Criteria is { Count: >= 2 and <= 50 }:
                    mapped["criteria"] = new JsonArray(score.Criteria.Select((value, i) => (JsonNode?)JsonValue.Create(value is null ? Index(i) : Text(value.Value))).ToArray());
                    break;
                default: throw new ProviderRequestException("Invalid Featherless classifier criteria.");
            }
            result[id] = mapped;
        }
        return result;
    }

    private static DecisionAnswer Answer(DecisionQuestion question, JsonElement answer)
    {
        if (String(answer, "type") != Type(question)) throw new JsonException("Featherless classifier answer type does not match the question.");
        if (question is DecisionBooleanQuestion)
        {
            var probability = DecisionResults.Probability(Property(answer, "noul"));
            if (probability is < 0.01 or > 0.99) throw new JsonException("Featherless predicate probability is outside its documented range.");
            return new DecisionBooleanAnswer { Probability = probability };
        }
        _ = DecisionResults.Probability(Property(answer, "confidence"));
        var probabilities = Property(answer, "probabilities");
        if (probabilities.ValueKind != JsonValueKind.Object) throw new JsonException("Missing Featherless probability distribution.");
        var values = probabilities.EnumerateObject().Select(field => (field.Name, DecisionResults.Probability(field.Value)));
        if (question is DecisionChoiceQuestion choice)
        {
            var distribution = DecisionResults.Distribution(values, choice.Criteria.Keys);
            var selected = String(answer, "choice");
            if (selected is null || !distribution.TryGetValue(selected, out var probability) || probability + 1e-6 < distribution.Values.Max())
                throw new JsonException("Invalid Featherless classifier choice.");
            return new DecisionChoiceAnswer { Choice = selected, Probabilities = distribution };
        }
        var levels = ((DecisionScoreQuestion)question).Criteria.Count;
        var indices = Enumerable.Range(0, levels).Select(Index).ToArray();
        var score = DecisionResults.Number(Property(answer, "score"));
        var legend = Property(answer, "legend");
        if (score < 0 || score > levels - 1 || legend.ValueKind != JsonValueKind.Object || legend.EnumerateObject().Count() != levels
            || indices.Any(index => !legend.TryGetProperty(index, out _))) throw new JsonException("Invalid Featherless classifier score or legend.");
        return new DecisionScoreAnswer { Score = score, Probabilities = DecisionResults.Distribution(values, indices) };
    }

    private static string Type(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;
    private static string Text(DecisionInput value) => value.Value.ValueKind == JsonValueKind.String ? value.Value.GetString()! : value.Value.GetRawText();
    private static string Describe(string label, string? description) => string.IsNullOrEmpty(description) ? label : $"{label}: {description}";
    private static string Question(int i) => "question-" + Index(i);
    private static string Option(int i) => "option-" + Index(i);
}
