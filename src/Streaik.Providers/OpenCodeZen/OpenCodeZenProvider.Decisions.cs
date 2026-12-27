using System.Globalization;
using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers;

internal sealed partial class OpenCodeZenProvider
{
    private const int MaxChoices = 52;
    private const int MaxLevels = 10;
    private const string OptionPrefix = "option-";

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (DecisionRequests.Options(request, Id).Any())
            throw new ProviderRequestException("OpenCode Zen decisions do not accept provider options.", 422);
        var state = request.State is [DecisionJsonPart json] ? json.Value
            : JsonSerializer.SerializeToElement(DecisionRequests.Messages(request.State, allowImages: false), DecisionRequests.Json);
        if (state.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new ProviderRequestException("OpenCode Zen requires decision state.");
        var questions = request.Questions.ToDictionary(pair => pair.Key, pair => Question(pair.Value), StringComparer.Ordinal);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, "/inference/systemone/v1/systemone",
            new { model = request.Model, state, questions }, Bearer(key), headers, DecisionRequests.Json, ct);
        if (!string.Equals(RequiredModel(raw), request.Model, StringComparison.Ordinal))
            throw new JsonException("OpenCode Zen returned a different decision model.");
        var native = Property(raw, "answers");
        if (native.ValueKind != JsonValueKind.Object || native.EnumerateObject().Count() != questions.Count
            || native.EnumerateObject().Select(pair => pair.Name).Distinct(StringComparer.Ordinal).Count() != questions.Count)
            throw new JsonException("OpenCode Zen must answer each question exactly once.");
        var answers = request.Questions.ToDictionary(pair => pair.Key, pair => ReadAnswer(pair.Value, Property(native, pair.Key)), StringComparer.Ordinal);
        var usage = Property(raw, "usage");
        return Sdk(Id, request.Model, NativeMediaOptions.SafeResult(raw, key), NativeHttp.SafeResponseMetadataHeaders(responseHeaders),
            answers, Integer(usage, "input_tokens"), Integer(usage, "output_tokens"));
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null
            || request.AdditionalProperties?.Count > 0)
            throw new ProviderRequestException("OpenCode Zen decisions do not accept safety identifiers, cache controls, or additional fields.", 422);
        if (request.Input.Messages?.Any(message => message.Content.Parts?.Any(part => part is OpenAIDecisionInputImage) == true) == true)
            throw new ProviderRequestException("OpenCode Zen decisions support text input only.", 422);

        var mapped = new DecisionRequest
        {
            Model = request.Model,
            State = [new DecisionJsonPart(request.Input.Text is { } text ? JsonSerializer.SerializeToElement(text)
                : JsonSerializer.SerializeToElement(new { messages = request.Input }, DecisionRequests.Json))]
        };
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            var item = question switch
            {
                OpenAIDecisionPredicateQuestion => (DecisionQuestion)new DecisionBooleanQuestion(),
                OpenAIDecisionChoiceQuestion { Choices.Count: >= 2 and <= MaxChoices } choice => new DecisionChoiceQuestion
                {
                    Criteria = choice.Choices.Select((option, j) => KeyValuePair.Create(OptionId(j),
                        Describe(option.Value.Value.ValueKind == JsonValueKind.String ? option.Value.Value.GetString()!
                            : option.Value.Value.GetRawText(), option.Description))).ToDictionary(StringComparer.Ordinal)
                },
                OpenAIDecisionScoreQuestion { Levels.Count: >= 2 and <= MaxLevels } score => new DecisionScoreQuestion
                {
                    Criteria = score.Levels.Select(level => Describe(level.Label, level.Description)).ToArray()
                },
                _ => throw new ProviderRequestException("OpenCode Zen accepts 2–52 choice options or 2–10 score levels.", 422)
            };
            item.Instructions = new DecisionInput(question.InstructionContent.Text
                ?? throw new ProviderRequestException("OpenCode Zen decision instructions must be text.", 422));
            mapped.Questions.Add(QuestionId(i), item);
        }

        var result = await DecideAsync(mapped, headers, ct);
        var rawAnswers = Property(result.ProviderMetadata![Id], "answers");
        var answers = request.Questions.Select((question, i) =>
        {
            var id = QuestionId(i);
            var raw = Property(rawAnswers, id);
            OpenAIDecisionAnswer answer = (question, result.Answers[id]) switch
            {
                (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer value) => new OpenAIDecisionPredicateAnswer { Probability = value.Probability },
                (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer value) => new OpenAIDecisionChoiceAnswer
                {
                    Choice = choice.Choices[int.Parse(value.Choice[OptionPrefix.Length..], CultureInfo.InvariantCulture)].Value,
                    Confidence = Probability(Property(raw, "confidence")),
                    Probabilities = choice.Choices.Select((option, j) => new OpenAIDecisionChoiceProbability
                        { Value = option.Value, Probability = value.Probabilities![OptionId(j)] }).ToArray()
                },
                (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer value) => new OpenAIDecisionScoreAnswer
                {
                    Score = value.Score / (score.Levels.Count - 1d), Confidence = Probability(Property(raw, "confidence")),
                    Probabilities = score.Levels.Select((level, j) => new OpenAIDecisionScoreProbability
                        { Label = level.Label, Value = j / (score.Levels.Count - 1d), Probability = value.Probabilities![DecisionRequests.Index(j)] }).ToArray()
                },
                _ => throw new JsonException("OpenCode Zen returned an unexpected answer type.")
            };
            answer.Name = question.Name;
            return answer;
        }).ToArray();
        var input = result.Usage!.InputTokens!.Value;
        var output = result.Usage.OutputTokens!.Value;
        if (input > int.MaxValue - output) throw new JsonException("Invalid OpenCode Zen total token count.");
        return new()
        {
            Model = request.Model, Answers = answers, Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = input + output },
            AdditionalProperties = new()
            {
                ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, DecisionRequests.Json),
                ["warnings"] = JsonSerializer.SerializeToElement(new[] { new { type = "other",
                    message = "OpenCode Zen does not report cached, cache-write, or reasoning tokens; detail counters default to zero." } }, DecisionRequests.Json)
            }
        };
    }

    private static Dictionary<string, object?> Question(DecisionQuestion question)
    {
        if (question.Instructions?.Value is not { ValueKind: JsonValueKind.String } instructions)
            throw new ProviderRequestException("OpenCode Zen decision instructions must be text.", 422);
        var payload = new Dictionary<string, object?> { ["type"] = NativeType(question), ["instructions"] = instructions.GetString() };
        switch (question)
        {
            case DecisionBooleanQuestion { Criteria: null }:
                break;
            case DecisionChoiceQuestion { Criteria.Count: >= 2 and <= MaxChoices } choice when choice.Criteria.All(item =>
                !string.IsNullOrWhiteSpace(item.Key) && (item.Value is null || item.Value.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null)):
                payload["criteria"] = choice.Criteria;
                break;
            case DecisionScoreQuestion { Criteria.Count: >= 2 and <= MaxLevels } score
                when score.Criteria.All(level => level?.Value.ValueKind == JsonValueKind.String):
                payload["criteria"] = score.Criteria;
                break;
            default:
                throw new ProviderRequestException("OpenCode Zen accepts predicates without criteria, 2–52 named text choices, or 2–10 text score levels.", 422);
        }
        return payload;
    }

    private static DecisionAnswer ReadAnswer(DecisionQuestion question, JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object || Property(answer, "type").ValueKind != JsonValueKind.Undefined && String(answer, "type") != NativeType(question))
            throw new JsonException("OpenCode Zen answer type does not match its question.");
        if (question is DecisionBooleanQuestion) return new DecisionBooleanAnswer { Probability = Probability(Property(answer, "noul")) };

        _ = Probability(Property(answer, "confidence"));
        if (question is DecisionChoiceQuestion choice)
        {
            var probabilities = ReadDistribution(answer, choice.Criteria.Keys);
            var selected = String(answer, "choice");
            if (selected is null || !probabilities.TryGetValue(selected, out var value) || value + 1e-6 < probabilities.Values.Max())
                throw new JsonException("OpenCode Zen returned an invalid choice.");
            return new DecisionChoiceAnswer { Choice = selected, Probabilities = probabilities };
        }
        if (question is DecisionScoreQuestion score)
        {
            var keys = Enumerable.Range(0, score.Criteria.Count).Select(DecisionRequests.Index).ToArray();
            var probabilities = ReadDistribution(answer, keys);
            var legend = Property(answer, "legend");
            if (legend.ValueKind != JsonValueKind.Object || legend.EnumerateObject().Count() != keys.Length
                || keys.Any(key => Property(legend, key).ValueKind != JsonValueKind.String))
                throw new JsonException("OpenCode Zen returned an invalid score legend.");
            var value = Number(Property(answer, "score"));
            if (value < 0 || value > keys.Length - 1 || Math.Abs(value - keys.Select((key, j) => probabilities[key] * j).Sum()) > 1e-6)
                throw new JsonException("OpenCode Zen returned an invalid weighted score.");
            return new DecisionScoreAnswer { Score = value, Probabilities = probabilities };
        }
        throw new JsonException("OpenCode Zen returned an unsupported answer.");
    }

    private static Dictionary<string, double> ReadDistribution(JsonElement answer, IEnumerable<string> keys)
        => Property(answer, "probabilities") is { ValueKind: JsonValueKind.Object } map
            ? Distribution(map.EnumerateObject().Select(pair => (pair.Name, Probability(pair.Value))), keys)
            : throw new JsonException("OpenCode Zen returned no probability distribution.");

    private static string NativeType(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;
    private static string QuestionId(int index) => "question-" + DecisionRequests.Index(index);
    private static string OptionId(int index) => OptionPrefix + DecisionRequests.Index(index);
    private static DecisionInput? Describe(string label, string? description) => new(string.IsNullOrEmpty(description) ? label : $"{label}: {description}");
}
