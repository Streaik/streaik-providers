using System.Globalization;
using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class VolinkProvider : IDecisionsProvider
{
    private const double ProbabilityTolerance = 1e-6;

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null
            || request.AdditionalProperties?.Count > 0)
            throw new ProviderRequestException("Volink Decisions does not accept safety identifiers, prompt caching, or additional options.", 422);
        if (request.Input.Messages?.Any(message => message.Content.Parts?.Any(part => part is OpenAIDecisionInputImage
            or OpenAIDecisionInputText { PromptCacheBreakpoint: not null }) == true) == true)
            throw new ProviderRequestException("Volink Decisions does not accept image input or prompt caching.", 422);

        var normalized = new DecisionRequest { Model = request.Model, State = [new DecisionJsonPart(JsonSerializer.SerializeToElement(request.Input, Json))] };
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            var instructions = new DecisionInput(question.InstructionContent.Text
                ?? throw new ProviderRequestException("Volink Decisions requires plain-text OpenAI instructions.", 422));
            normalized.Questions[QuestionId(i)] = question switch
            {
                OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion { Instructions = instructions },
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion { Instructions = instructions,
                    Criteria = choice.Choices.Select((option, index) => (Key: OptionId(index), Value: option))
                        .ToDictionary(item => item.Key, item => (DecisionInput?)Describe(item.Value.Value.Value.GetRawText(), item.Value.Description), StringComparer.Ordinal) },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion { Instructions = instructions,
                    Criteria = score.Levels.Select(level => (DecisionInput?)Describe(level.Label, level.Description)).ToArray() },
                _ => throw new ProviderRequestException("Unsupported Volink decision question.", 422)
            };
        }

        var (result, raw) = await DecideNativeAsync(normalized, headers, ct);
        var answers = request.Questions.Select((question, index) =>
        {
            var id = QuestionId(index);
            var native = raw.GetProperty("answers").GetProperty(id);
            OpenAIDecisionAnswer answer = (question, result.Answers[id]) switch
            {
                (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer boolean) => new OpenAIDecisionPredicateAnswer { Probability = boolean.Probability },
                (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer selected) => new OpenAIDecisionChoiceAnswer
                {
                    Choice = choice.Choices[int.Parse(selected.Choice.AsSpan("option-".Length), CultureInfo.InvariantCulture)].Value,
                    Confidence = ReadProbability(native.GetProperty("confidence")),
                    Probabilities = choice.Choices.Select((option, i) => new OpenAIDecisionChoiceProbability
                        { Value = option.Value, Probability = selected.Probabilities![OptionId(i)] }).ToArray()
                },
                (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer scored) => new OpenAIDecisionScoreAnswer
                {
                    Score = scored.Score / (score.Levels.Count - 1d), Confidence = ReadProbability(native.GetProperty("confidence")),
                    Probabilities = score.Levels.Select((level, i) => new OpenAIDecisionScoreProbability
                        { Label = level.Label, Value = i / (score.Levels.Count - 1d), Probability = scored.Probabilities![Index(i)] }).ToArray()
                },
                _ => throw new JsonException("Unexpected Volink decision answer.")
            };
            answer.Name = question.Name;
            return answer;
        }).ToArray();
        var input = result.Usage!.InputTokens!.Value;
        var output = result.Usage.OutputTokens!.Value;
        return new()
        {
            Model = String(raw, "model")!, Answers = answers,
            Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = input + output },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, Json) }
        };
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await DecideNativeAsync(request, headers, ct)).Result;

    private async Task<(DecisionResponse Result, JsonElement Raw)> DecideNativeAsync(DecisionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (DecisionRequests.Options(request, Id).Any())
            throw new ProviderRequestException("Volink Decisions does not support additional provider options.", 422);

        var questions = request.Questions.ToDictionary(pair => pair.Key, pair => WireQuestion(pair.Value), StringComparer.Ordinal);
        var state = DecisionRequests.State(request, allowImages: false);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, "systemone",
            new { model = request.Model, state, questions }, Bearer(key), headers, Json, ct);
        if (String(raw, "model") is not { } model || string.IsNullOrWhiteSpace(model)) throw new JsonException("Missing Volink decision model.");
        var nativeAnswers = Property(raw, "answers");
        if (nativeAnswers.ValueKind != JsonValueKind.Object || nativeAnswers.EnumerateObject().Count() != questions.Count
            || nativeAnswers.EnumerateObject().Select(answer => answer.Name).Distinct(StringComparer.Ordinal).Count() != questions.Count
            || questions.Keys.Any(question => !nativeAnswers.TryGetProperty(question, out _)))
            throw new JsonException("Volink must answer each submitted question exactly once.");
        var answers = request.Questions.ToDictionary(pair => pair.Key,
            pair => ReadAnswer(nativeAnswers.GetProperty(pair.Key), pair.Value), StringComparer.Ordinal);
        var usage = Property(raw, "usage");
        if (Integer(usage, "input_tokens") is not (>= 0 and var input) || Integer(usage, "output_tokens") is not (>= 0 and var output)
            || (long)input + output > int.MaxValue) throw new JsonException("Invalid Volink decision usage.");
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var result = new DecisionResponse
        {
            Answers = answers, Usage = new() { InputTokens = input, OutputTokens = output },
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { ModelId = $"{Id}/{model}", Timestamp = DateTimeOffset.UtcNow,
                Id = responseHeaders.GetValueOrDefault("x-request-id"), Headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders), Body = safe }
        };
        return (result, raw);
    }

    private static Dictionary<string, object> WireQuestion(DecisionQuestion question)
    {
        var result = new Dictionary<string, object> { ["type"] = WireType(question), ["instructions"] = question.Instructions!.Value };
        switch (question)
        {
            case DecisionBooleanQuestion { Criteria: { } criteria }: result["criteria"] = criteria; break;
            case DecisionBooleanQuestion: break;
            case DecisionChoiceQuestion choice when choice.Criteria.Count is >= 2 and <= 26 && choice.Criteria.Keys.All(id => !string.IsNullOrWhiteSpace(id)):
                result["criteria"] = choice.Criteria; break;
            case DecisionScoreQuestion score when score.Criteria.Count >= 2 && score.Criteria.All(level => level is not null):
                result["criteria"] = score.Criteria; break;
            default: throw new ProviderRequestException("Volink choices require 2–26 named options and scores require at least two nonnull levels.", 422);
        }
        return result;
    }

    private static DecisionAnswer ReadAnswer(JsonElement answer, DecisionQuestion question)
    {
        if (String(answer, "type") != WireType(question)) throw new JsonException("Volink answer type does not match the question.");
        if (question is DecisionBooleanQuestion) return new DecisionBooleanAnswer { Probability = ReadProbability(Property(answer, "noul")) };
        ReadProbability(Property(answer, "confidence"));
        if (question is DecisionChoiceQuestion choice)
        {
            var probabilities = Distribution(Property(answer, "probabilities"), choice.Criteria.Keys);
            if (String(answer, "choice") is not { } selected || !probabilities.TryGetValue(selected, out var probability)
                || probability + ProbabilityTolerance < probabilities.Values.Max()) throw new JsonException("Volink selected a non-maximal option.");
            return new DecisionChoiceAnswer { Choice = selected, Probabilities = probabilities };
        }
        if (question is DecisionScoreQuestion score)
        {
            var keys = Enumerable.Range(0, score.Criteria.Count).Select(Index).ToArray();
            var probabilities = Distribution(Property(answer, "probabilities"), keys);
            var legend = Property(answer, "legend");
            if (legend.ValueKind != JsonValueKind.Object || legend.EnumerateObject().Count() != keys.Length
                || keys.Select((key, i) => (key, i)).Any(entry => !legend.TryGetProperty(entry.key, out var level)
                    || !JsonElement.DeepEquals(level, score.Criteria[entry.i]!.Value))) throw new JsonException("Volink score legend does not match the rubric.");
            var expected = keys.Select((key, i) => i * probabilities[key]).Sum();
            if (Property(answer, "score") is not { ValueKind: JsonValueKind.Number } value || !value.TryGetDouble(out var weighted)
                || !double.IsFinite(weighted) || weighted < 0 || weighted > keys.Length - 1 || Math.Abs(weighted - expected) > ProbabilityTolerance)
                throw new JsonException("Invalid Volink weighted score.");
            return new DecisionScoreAnswer { Score = weighted, Probabilities = probabilities };
        }
        throw new JsonException("Unexpected Volink decision question.");
    }

    private static double ReadProbability(JsonElement value)
        => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var probability) && double.IsFinite(probability) && probability is >= 0 and <= 1
            ? probability : throw new JsonException("Volink probability must be finite and in [0, 1].");

    private static Dictionary<string, double> Distribution(JsonElement value, IEnumerable<string> keys)
    {
        var expected = keys.ToHashSet(StringComparer.Ordinal);
        var probabilities = new Dictionary<string, double>(StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a Volink probability map.");
        foreach (var property in value.EnumerateObject())
            if (!expected.Contains(property.Name) || !probabilities.TryAdd(property.Name, ReadProbability(property.Value)))
                throw new JsonException("Unknown or duplicate Volink probability key.");
        if (probabilities.Count != expected.Count || Math.Abs(probabilities.Values.Sum() - 1) > ProbabilityTolerance)
            throw new JsonException("Incomplete or unnormalized Volink probability map.");
        return probabilities;
    }

    private static string WireType(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;
    private static string Index(int index) => index.ToString(CultureInfo.InvariantCulture);
    private static string QuestionId(int index) => "question-" + Index(index);
    private static string OptionId(int index) => "option-" + Index(index);
    private static DecisionInput Describe(string label, string? description) => new(string.IsNullOrEmpty(description) ? label : $"{label}: {description}");
}
