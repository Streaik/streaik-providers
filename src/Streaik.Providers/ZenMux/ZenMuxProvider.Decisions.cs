using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class ZenMuxProvider : IDecisionsProvider
{
    private static readonly HashSet<string> DecisionFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "state", "input", "questions", "stream", "safety_identifier" };

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        return SystemOneAsync(request.Model, DecisionRequests.State(request, allowImages: false), request.Questions,
            ReadScoped(Id, request.ProviderOptions, DecisionFields), headers, ct);
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.Input.Messages?.Any(message =>
            message.Content.Parts?.Any(part => part is OpenAIDecisionInputImage) == true) == true)
            throw new ProviderRequestException("ZenMux Decisions does not support OpenAI image inputs or safety_identifier.", 422);

        var questions = new Dictionary<string, DecisionQuestion>(StringComparer.Ordinal);
        string QuestionId(int index) => "question-" + DecisionRequests.Index(index);
        string OptionId(int index) => "option-" + DecisionRequests.Index(index);
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            var instructions = new DecisionInput(question.InstructionContent.Text ?? JsonSerializer.SerializeToElement(question.InstructionContent, Json).GetRawText());
            questions[QuestionId(i)] = question switch
            {
                OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion { Instructions = instructions },
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion { Instructions = instructions, Criteria = choice.Choices
                    .Select((option, index) => (Id: OptionId(index), Value: new DecisionInput(option.Description ?? "")))
                    .ToDictionary(option => option.Id, option => (DecisionInput?)option.Value, StringComparer.Ordinal) },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion { Instructions = instructions, Criteria = score.Levels
                    .Select(level => (DecisionInput?)new DecisionInput(string.IsNullOrEmpty(level.Description) ? level.Label : $"{level.Label}: {level.Description}")).ToArray() },
                _ => throw new ProviderRequestException("Unsupported ZenMux decision question.")
            };
        }
        var result = await SystemOneAsync(request.Model, JsonSerializer.SerializeToElement(request.Input, Json), questions,
            Read(Id, request.AdditionalProperties, DecisionFields), headers, ct);
        var raw = result.ProviderMetadata![Id];
        var answers = new List<OpenAIDecisionAnswer>();
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            var answer = result.Answers[QuestionId(i)];
            var native = Property(Property(raw, "answers"), QuestionId(i));
            OpenAIDecisionAnswer output = (question, answer) switch
            {
                (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer boolean) => new OpenAIDecisionPredicateAnswer { Probability = boolean.Probability },
                (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer selected) => new OpenAIDecisionChoiceAnswer
                {
                    Choice = choice.Choices[Enumerable.Range(0, choice.Choices.Count).First(index => OptionId(index) == selected.Choice)].Value,
                    Confidence = Probability(native, "confidence"),
                    Probabilities = choice.Choices.Select((option, index) => new OpenAIDecisionChoiceProbability
                        { Value = option.Value, Probability = selected.Probabilities![OptionId(index)] }).ToArray()
                },
                (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer scored) => new OpenAIDecisionScoreAnswer
                {
                    Score = scored.Score / (score.Levels.Count - 1), Confidence = Probability(native, "confidence"),
                    Probabilities = score.Levels.Select((level, index) => new OpenAIDecisionScoreProbability
                        { Label = level.Label, Value = index / (score.Levels.Count - 1d), Probability = scored.Probabilities![DecisionRequests.Index(index)] }).ToArray()
                },
                _ => throw new JsonException("ZenMux decision answer did not match its question.")
            };
            output.Name = question.Name;
            answers.Add(output);
        }
        var input = result.Usage?.InputTokens ?? 0;
        var outputTokens = result.Usage?.OutputTokens ?? 0;
        return new() { Model = String(raw, "model") ?? request.Model, Answers = answers,
            Usage = new() { InputTokens = input, OutputTokens = outputTokens, TotalTokens = checked(input + outputTokens) },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, Json) } };
    }

    private async Task<DecisionResponse> SystemOneAsync(string model, JsonElement state, IReadOnlyDictionary<string, DecisionQuestion> questions,
        Dictionary<string, JsonElement> fields, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (state.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new ProviderRequestException("ZenMux System One requires non-null decision state.");
        Set(fields, "model", model);
        Set(fields, "state", state);
        Set(fields, "questions", questions.ToDictionary(item => item.Key, item => QuestionBody(item.Value), StringComparer.Ordinal));
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "systemone", fields, Bearer(key), headers, Json, ct);
        var body = SafeResult(raw, key);
        var nativeAnswers = Property(body, "answers");
        if (nativeAnswers.ValueKind != JsonValueKind.Object || nativeAnswers.EnumerateObject().Count() != questions.Count)
            throw new JsonException("ZenMux must return one decision answer per question.");
        var answers = questions.ToDictionary(item => item.Key, item => ParseAnswer(item.Value, Property(nativeAnswers, item.Key)), StringComparer.Ordinal);
        var usage = Property(body, "usage");
        int Count(string name) => Property(usage, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) ? count : 0;
        var safeHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        if (String(body, "request_id") is { } id) safeHeaders["x-request-id"] = id;
        return DecisionResults.Sdk(Id, String(body, "model") ?? model, body, safeHeaders, answers, Count("input_tokens"), Count("output_tokens"));
    }

    private static Dictionary<string, object> QuestionBody(DecisionQuestion question)
    {
        var fields = new Dictionary<string, object> { ["type"] = question is DecisionBooleanQuestion ? "noul" : question.Type,
            ["instructions"] = question.Instructions?.Value ?? throw new ProviderRequestException("ZenMux decisions require question instructions.") };
        switch (question)
        {
            case DecisionBooleanQuestion { Criteria: { } rubric }:
                var criteria = new Dictionary<string, JsonElement>();
                if (rubric.True is not null) criteria["true"] = rubric.True.Value;
                if (rubric.False is not null) criteria["false"] = rubric.False.Value;
                if (criteria.Count > 0) fields["criteria"] = criteria;
                break;
            case DecisionBooleanQuestion: break;
            case DecisionChoiceQuestion choice when choice.Criteria.Count > 0 && choice.Criteria.Keys.All(id => !string.IsNullOrWhiteSpace(id)):
                fields["criteria"] = choice.Criteria.ToDictionary(option => option.Key, option => option.Value?.Value ?? JsonSerializer.SerializeToElement("", Json));
                break;
            case DecisionScoreQuestion score when score.Criteria.Count >= 2 && score.Criteria.All(level => level is not null):
                fields["criteria"] = score.Criteria.Select(level => level!.Value).ToArray();
                break;
            default: throw new ProviderRequestException("Invalid ZenMux decision criteria.", 422);
        }
        return fields;
    }

    private static DecisionAnswer ParseAnswer(DecisionQuestion question, JsonElement reply)
    {
        if (String(reply, "type") != (question is DecisionBooleanQuestion ? "noul" : question.Type))
            throw new JsonException("ZenMux decision answer type does not match its question.");
        var native = Property(reply, "probabilities");
        Dictionary<string, double> Distribution(IEnumerable<string> keys) => native.ValueKind == JsonValueKind.Object
            ? DecisionResults.Distribution(native.EnumerateObject().Select(field => (field.Name, DecisionResults.Probability(field.Value))), keys)
            : throw new JsonException("ZenMux decision probabilities must be an object.");
        switch (question)
        {
            case DecisionBooleanQuestion: return new DecisionBooleanAnswer { Probability = Probability(reply, "noul") };
            case DecisionChoiceQuestion choice:
                _ = Probability(reply, "confidence");
                var probabilities = Distribution(choice.Criteria.Keys);
                var selected = String(reply, "choice");
                if (selected is null || !probabilities.TryGetValue(selected, out var p) || p + 1e-6 < probabilities.Values.Max())
                    throw new JsonException("Invalid ZenMux decision choice.");
                return new DecisionChoiceAnswer { Choice = selected, Probabilities = probabilities };
            case DecisionScoreQuestion score:
                _ = Probability(reply, "confidence");
                var keys = Enumerable.Range(0, score.Criteria.Count).Select(DecisionRequests.Index).ToArray();
                var distribution = Distribution(keys);
                var value = DecisionResults.Number(Property(reply, "score"));
                var legend = Property(reply, "legend");
                if (legend.ValueKind != JsonValueKind.Object || legend.EnumerateObject().Count() != keys.Length
                    || keys.Where((id, index) => !JsonElement.DeepEquals(Property(legend, id), score.Criteria[index]!.Value)).Any()
                    || Math.Abs(value - keys.Select((id, index) => index * distribution[id]).Sum()) > 1e-6)
                    throw new JsonException("Invalid ZenMux score or legend.");
                return new DecisionScoreAnswer { Score = value, Probabilities = distribution };
            default: throw new JsonException("Unsupported ZenMux decision answer.");
        }
    }

    private static double Probability(JsonElement value, string key) => DecisionResults.Probability(Property(value, key));
}
