using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.DeepInfra;

internal sealed partial class DeepInfraProvider : IDecisionsProvider
{
    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.Questions.Count > 64) throw new ProviderRequestException("DeepInfra supports at most 64 decision questions.");
        if (DecisionRequests.Options(request, Id).Any()) throw new ProviderRequestException("DeepInfra Decisions does not accept provider options.");

        var questions = new JsonObject();
        foreach (var (id, question) in request.Questions)
        {
            var criteria = question switch
            {
                DecisionBooleanQuestion boolean => JsonSerializer.SerializeToNode(boolean.Criteria, Json),
                DecisionChoiceQuestion { Criteria.Count: >= 2 and <= 52 } choice => JsonSerializer.SerializeToNode(choice.Criteria, Json),
                DecisionScoreQuestion { Criteria.Count: >= 2 and <= 10 } score when score.Criteria.All(level => level is not null)
                    => JsonSerializer.SerializeToNode(score.Criteria, Json),
                _ => throw new ProviderRequestException($"Question '{id}' must have 2–52 choices or 2–10 nonnull score levels.")
            };
            var mapped = new JsonObject { ["type"] = NativeQuestionType(question), ["instructions"] = JsonSerializer.SerializeToNode(question.Instructions, Json) };
            if (criteria is not null) mapped["criteria"] = criteria;
            questions[id] = mapped;
        }

        using var client = CreateClient();
        // State is structured evidence on this upstream, not an OpenAI conversation request.
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "v1/decisions",
            new { model = request.Model, state = DecisionRequests.State(request, allowImages: false), questions }, Bearer(ApiKey()), headers, Json, ct);
        var native = Property(body, "answers");
        if (String(body, "model") != request.Model || native.ValueKind != JsonValueKind.Object || native.EnumerateObject().Count() != questions.Count)
            throw new JsonException("DeepInfra returned mismatched decision answers.");
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
        foreach (var (id, question) in request.Questions)
        {
            var answer = Property(native, id);
            if (answer.ValueKind != JsonValueKind.Object || Property(answer, "type").ValueKind != JsonValueKind.Undefined
                && String(answer, "type") != NativeQuestionType(question)) throw new JsonException("Decision answer type does not match question.");
            answers[id] = question switch
            {
                DecisionBooleanQuestion => new DecisionBooleanAnswer { Probability = Probability(Property(answer, "noul")) },
                DecisionChoiceQuestion choice => ReadChoice(answer, choice),
                DecisionScoreQuestion score => ReadScore(answer, score),
                _ => throw new JsonException("Unsupported DeepInfra question type.")
            };
        }
        var usage = Property(body, "usage");
        var input = UsageTokens(usage, "input_tokens");
        var output = UsageTokens(usage, "output_tokens");
        return new() { Answers = answers, Usage = new() { InputTokens = input, OutputTokens = output },
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body), Response = new() { Body = body, ModelId = request.Model,
                Id = String(body, "id"), Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) } };
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null || request.AdditionalProperties?.Count > 0)
            throw new ProviderRequestException("DeepInfra Decisions does not support safety identifiers, prompt cache options or additional OpenAI fields.");
        if (request.Input.Messages?.Any(message => message.Content.Parts?.Any(part => part is OpenAIDecisionInputImage) == true) == true
            || request.Questions.Any(question => question.InstructionContent.Parts?.Any(part => part is OpenAIDecisionInputImage) == true))
            throw new ProviderRequestException("DeepInfra Decisions does not support OpenAI image input parts.");

        var mapped = new DecisionRequest { Model = request.Model, State = [new DecisionJsonPart(JsonSerializer.SerializeToElement(request.Input, Json))] };
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            var instruction = new DecisionInput(JsonSerializer.SerializeToElement(question.InstructionContent, Json));
            mapped.Questions[QuestionId(i)] = question switch
            {
                OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion { Instructions = instruction },
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion { Instructions = instruction,
                    Criteria = choice.Choices.Select((option, j) => (Id: OptionId(j), Description: (DecisionInput?)new DecisionInput(Describe(
                        option.Value.Value.ValueKind == JsonValueKind.String ? option.Value.Value.GetString()! : option.Value.Value.GetRawText(), option.Description))))
                        .ToDictionary(x => x.Id, x => x.Description, StringComparer.Ordinal) },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion { Instructions = instruction,
                    Criteria = score.Levels.Select(level => (DecisionInput?)new DecisionInput(Describe(level.Label, level.Description))).ToArray() },
                _ => throw new ProviderRequestException("Unsupported DeepInfra question.")
            };
        }

        var result = await DecideAsync(mapped, headers, ct);
        var native = result.ProviderMetadata![Id];
        var answers = request.Questions.Select((question, i) =>
        {
            var id = QuestionId(i);
            var original = Property(Property(native, "answers"), id);
            OpenAIDecisionAnswer answer = (question, result.Answers[id]) switch
            {
                (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer boolean) => new OpenAIDecisionPredicateAnswer { Probability = boolean.Probability },
                (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer selected) => new OpenAIDecisionChoiceAnswer
                {
                    Choice = choice.Choices[int.Parse(selected.Choice.AsSpan("option-".Length), CultureInfo.InvariantCulture)].Value,
                    Confidence = Probability(Property(original, "confidence")),
                    Probabilities = choice.Choices.Select((option, j) => new OpenAIDecisionChoiceProbability
                        { Value = option.Value, Probability = selected.Probabilities![OptionId(j)] }).ToArray()
                },
                (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer scored) => new OpenAIDecisionScoreAnswer
                {
                    Score = scored.Score / (score.Levels.Count - 1d), Confidence = Probability(Property(original, "confidence")),
                    Probabilities = score.Levels.Select((level, j) => new OpenAIDecisionScoreProbability
                        { Label = level.Label, Value = j / (score.Levels.Count - 1d), Probability = scored.Probabilities![DecisionRequests.Index(j)] }).ToArray()
                },
                _ => throw new JsonException("Unexpected DeepInfra answer type.")
            };
            answer.Name = question.Name;
            return answer;
        }).ToArray();
        var input = result.Usage!.InputTokens!.Value;
        var output = result.Usage.OutputTokens!.Value;
        return new() { Model = request.Model, Answers = answers, Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = checked(input + output) },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, Json),
                ["warnings"] = JsonSerializer.SerializeToElement(new[] { new { type = "other",
                    message = "DeepInfra does not report cache or reasoning token details. OpenAI score values use an evenly spaced [0,1] scale." } }, Json) } };
    }

    private static DecisionChoiceAnswer ReadChoice(JsonElement answer, DecisionChoiceQuestion question)
    {
        Probability(Property(answer, "confidence"));
        var distribution = Distribution(Property(answer, "probabilities"), question.Criteria.Keys);
        if (String(answer, "choice") is not { } chosen || !distribution.TryGetValue(chosen, out var p) || p + 1e-6 < distribution.Values.Max())
            throw new JsonException("Invalid DeepInfra decision choice.");
        return new() { Choice = chosen, Probabilities = distribution };
    }

    private static DecisionScoreAnswer ReadScore(JsonElement answer, DecisionScoreQuestion question)
    {
        Probability(Property(answer, "confidence"));
        var keys = Enumerable.Range(0, question.Criteria.Count).Select(DecisionRequests.Index).ToArray();
        var distribution = Distribution(Property(answer, "probabilities"), keys);
        var legend = Property(answer, "legend");
        if (legend.ValueKind != JsonValueKind.Object || legend.EnumerateObject().Count() != keys.Length || keys.Any(key => String(legend, key) is null))
            throw new JsonException("Invalid DeepInfra score legend.");
        var score = Property(answer, "score");
        if (score.ValueKind != JsonValueKind.Number || !score.TryGetDouble(out var value) || !double.IsFinite(value) || value < 0 || value > keys.Length - 1
            || Math.Abs(value - keys.Select((key, i) => distribution[key] * i).Sum()) > 1e-6) throw new JsonException("Invalid DeepInfra weighted score.");
        return new() { Score = value, Probabilities = distribution };
    }

    private static double Probability(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var p) && p is >= 0 and <= 1
        ? p : throw new JsonException("Invalid DeepInfra probability.");

    private static Dictionary<string, double> Distribution(JsonElement value, IEnumerable<string> keys)
    {
        var expected = keys.ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Missing DeepInfra probability distribution.");
        foreach (var property in value.EnumerateObject())
            if (!expected.Contains(property.Name) || !result.TryAdd(property.Name, Probability(property.Value))) throw new JsonException("Invalid probability key.");
        if (result.Count != expected.Count || Math.Abs(result.Values.Sum() - 1) > 1e-6) throw new JsonException("Invalid DeepInfra probability distribution.");
        return result;
    }

    private static int UsageTokens(JsonElement usage, string name) => Property(usage, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var count) && count >= 0 ? count : throw new JsonException("Invalid DeepInfra decision usage.");
    private static string NativeQuestionType(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;
    private static string QuestionId(int i) => "question-" + DecisionRequests.Index(i);
    private static string OptionId(int i) => "option-" + DecisionRequests.Index(i);
    private static string Describe(string label, string? description) => string.IsNullOrEmpty(description) ? label : $"{label}: {description}";
}
