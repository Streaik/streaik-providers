using System.Globalization;
using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SubQProvider
{
    private const string OptionPrefix = "option-";
    private static string OptionId(int index) => OptionPrefix + DecisionRequests.Index(index);
    private static string QuestionId(int index) => "question-" + DecisionRequests.Index(index);

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null
            || request.AdditionalProperties?.Count > 0)
            throw new ProviderRequestException("SubQ Decisions does not support safety identifiers, prompt cache controls or additional fields.", 422);
        if (request.Questions.Count > MaxQuestions)
            throw new ProviderRequestException($"SubQ supports at most {MaxQuestions} decision questions.");

        var sdk = new DecisionRequest { Model = request.Model, State = new(JsonSerializer.SerializeToElement(request.Input, Json)) };
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            var instructions = new DecisionInput(JsonSerializer.SerializeToElement(question.InstructionContent, Json));
            sdk.Questions[QuestionId(i)] = question switch
            {
                OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion { Instructions = instructions },
                OpenAIDecisionChoiceQuestion { Choices.Count: >= 2 and <= 255 } choice => new DecisionChoiceQuestion
                {
                    Instructions = instructions,
                    Criteria = choice.Choices.Select((option, j) => KeyValuePair.Create(OptionId(j),
                        (DecisionInput?)Describe(option.Value.Value.ValueKind == JsonValueKind.String
                            ? option.Value.Value.GetString()! : option.Value.Value.GetRawText(), option.Description))).ToDictionary(StringComparer.Ordinal)
                },
                OpenAIDecisionScoreQuestion { Levels.Count: >= 2 and <= 10 } score => new DecisionScoreQuestion
                {
                    Instructions = instructions,
                    Criteria = score.Levels.Select(level => (DecisionInput?)Describe(level.Label, level.Description)).ToArray()
                },
                _ => throw new ProviderRequestException("SubQ accepts 2–255 choice options or 2–10 score levels per question.")
            };
        }

        var result = await DecideAsync(sdk, headers, ct);
        var rawAnswers = Property(result.ProviderMetadata![Id], "answers");
        var answers = request.Questions.Select((question, i) =>
        {
            var id = QuestionId(i);
            var raw = Property(rawAnswers, id);
            OpenAIDecisionAnswer answer = (question, result.Answers[id]) switch
            {
                (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer boolean) => new OpenAIDecisionPredicateAnswer { Probability = boolean.Probability },
                (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer selected) => new OpenAIDecisionChoiceAnswer
                {
                    Choice = choice.Choices[int.Parse(selected.Choice[OptionPrefix.Length..], CultureInfo.InvariantCulture)].Value,
                    Confidence = Probability(Property(raw, "confidence")),
                    Probabilities = choice.Choices.Select((option, j) => new OpenAIDecisionChoiceProbability
                        { Value = option.Value, Probability = selected.Probabilities![OptionId(j)] }).ToArray()
                },
                (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer scored) => new OpenAIDecisionScoreAnswer
                {
                    Score = scored.Score / (score.Levels.Count - 1d),
                    Confidence = Probability(Property(raw, "confidence")),
                    Probabilities = score.Levels.Select((level, j) => new OpenAIDecisionScoreProbability
                        { Label = level.Label, Value = j / (score.Levels.Count - 1d), Probability = scored.Probabilities![DecisionRequests.Index(j)] }).ToArray()
                },
                _ => throw new JsonException("Unexpected SubQ decision answer type.")
            };
            answer.Name = question.Name;
            return answer;
        }).ToArray();

        var input = result.Usage?.InputTokens ?? 0;
        var output = result.Usage?.OutputTokens ?? 0;
        if (input > int.MaxValue - output) throw new JsonException("Invalid SubQ total token count.");
        return new()
        {
            Model = NativeModel(request.Model), Answers = answers,
            Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = input + output },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, Json) }
        };
    }

    private static DecisionInput Describe(string label, string? description)
        => new(string.IsNullOrWhiteSpace(description) ? label : $"{label}: {description}");
}
