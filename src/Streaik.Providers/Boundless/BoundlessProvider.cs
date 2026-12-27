using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Boundless;

public static class BoundlessProviderRegistration
{
    public static IServiceCollection AddBoundless(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BoundlessProvider.Id, "https://api.inference.boundless.network/v1/");
        return services.AddProvider<BoundlessProvider>(BoundlessProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class BoundlessProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages"), IDecisionsProvider
{
    internal const string Id = "boundless";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            model.Type = model.Id.Equals("convaiinnovations/laya", StringComparison.OrdinalIgnoreCase)
                || model.Id.Equals("laya", StringComparison.OrdinalIgnoreCase) ? "decision" : "language";
            yield return model;
        }
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "state", "questions", "stream", "reasoning", "max_output_tokens" });
        var questions = new Dictionary<string, object>();
        foreach (var (id, question) in request.Questions)
        {
            object? criteria = question switch
            {
                DecisionBooleanQuestion boolean => boolean.Criteria,
                DecisionChoiceQuestion choice when choice.Criteria.Count >= 2 => choice.Criteria,
                DecisionScoreQuestion score when score.Criteria.Count >= 2 && score.Criteria.All(level => level is not null) => score.Criteria,
                _ => throw new ProviderRequestException($"Invalid Boundless criteria for '{id}'.", 422)
            };
            var mapped = new Dictionary<string, object?> { ["type"] = QuestionType(question), ["instructions"] = question.Instructions };
            if (criteria is not null) mapped["criteria"] = criteria;
            questions[id] = mapped;
        }
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "state", DecisionRequests.State(request, allowImages: false));
        NativeMediaOptions.Set(payload, "questions", questions);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "systemone", payload, NativeHttp.Bearer(key), headers, Json, ct);
        var body = NativeMediaOptions.SafeResult(raw, key);
        var answers = Property(body, "answers");
        if (answers.ValueKind != JsonValueKind.Object || answers.EnumerateObject().Count() != questions.Count)
            throw new JsonException("Invalid Boundless decision answers.");
        var mappedAnswers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
        foreach (var (id, question) in request.Questions)
        {
            var answer = Property(answers, id);
            if (answer.ValueKind != JsonValueKind.Object || String(answer, "type") is { } type && type != QuestionType(question))
                throw new JsonException("Boundless returned an unexpected decision answer type.");
            mappedAnswers[id] = question switch
            {
                DecisionBooleanQuestion => new DecisionBooleanAnswer { Probability = Probability(Property(answer, "noul")) },
                DecisionChoiceQuestion choice => Choice(answer, choice),
                DecisionScoreQuestion score => Score(answer, score),
                _ => throw new JsonException("Unexpected Boundless decision answer.")
            };
        }
        var usage = Property(body, "usage");
        var input = Tokens(usage, "input_tokens");
        var output = Tokens(usage, "output_tokens");
        var safeHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        return new() { Answers = mappedAnswers, Usage = new() { InputTokens = input, OutputTokens = output }, Warnings = [],
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body), Response = new() { ModelId = request.Model, Timestamp = DateTimeOffset.UtcNow,
                Id = safeHeaders.GetValueOrDefault("x-request-id"), Headers = safeHeaders, Body = body } };
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null)
            throw new ProviderRequestException("Boundless System One does not support safety identifiers or prompt cache controls.", 422);
        if (request.Input.Items?.Any(item => item is OpenAIDecisionInputMessage message
            && message.Content.Parts?.Any(part => part is OpenAIDecisionInputImage) == true) == true)
            throw new ProviderRequestException("Boundless System One does not support OpenAI image input parts.", 422);
        var sdk = new DecisionRequest { Model = request.Model, State = [new DecisionJsonPart(JsonSerializer.SerializeToElement(request.Input, Json))] };
        if (request.AdditionalProperties is { Count: > 0 } extensions)
        {
            var options = extensions.Where(field => field.Key != Id).ToDictionary();
            if (extensions.TryGetValue(Id, out var scoped))
            {
                if (scoped.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Boundless options must be an object.");
                foreach (var field in scoped.EnumerateObject()) options.TryAdd(field.Name, field.Value);
            }
            sdk.ProviderOptions = NativeMediaOptions.Metadata(Id, options);
        }
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            var instructions = new DecisionInput(JsonSerializer.SerializeToElement(question.InstructionContent, Json));
            sdk.Questions[QuestionId(i)] = question switch
            {
                OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion { Instructions = instructions },
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion { Instructions = instructions, Criteria = choice.Choices
                    .Select((option, j) => KeyValuePair.Create(OptionId(j), (DecisionInput?)Describe(option.Value.Value.ValueKind == JsonValueKind.String
                        ? option.Value.Value.GetString()! : option.Value.Value.GetRawText(), option.Description)))
                    .ToDictionary(StringComparer.Ordinal) },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion { Instructions = instructions,
                    Criteria = score.Levels.Select(level => (DecisionInput?)Describe(level.Label, level.Description)).ToArray() },
                _ => throw new ProviderRequestException("Unsupported Boundless decision question.", 422)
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
                    Choice = choice.Choices[int.Parse(selected.Choice["option-".Length..], CultureInfo.InvariantCulture)].Value,
                    Confidence = Probability(Property(raw, "confidence")),
                    Probabilities = choice.Choices.Select((option, j) => new OpenAIDecisionChoiceProbability
                        { Value = option.Value, Probability = selected.Probabilities![OptionId(j)] }).ToArray()
                },
                (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer scored) => new OpenAIDecisionScoreAnswer
                {
                    Score = scored.Score / (score.Levels.Count - 1d), Confidence = Probability(Property(raw, "confidence")),
                    Probabilities = score.Levels.Select((level, j) => new OpenAIDecisionScoreProbability
                        { Label = level.Label, Value = j / (score.Levels.Count - 1d), Probability = scored.Probabilities![DecisionRequests.Index(j)] }).ToArray()
                },
                _ => throw new JsonException("Unexpected Boundless decision answer type.")
            };
            answer.Name = question.Name;
            return answer;
        }).ToArray();
        var input = result.Usage!.InputTokens!.Value;
        var output = result.Usage.OutputTokens!.Value;
        if (input > int.MaxValue - output) throw new JsonException("Invalid Boundless total token count.");
        return new() { Model = request.Model, Answers = answers, Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = input + output },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, Json),
                ["warnings"] = JsonSerializer.SerializeToElement(new[] { new { type = "other",
                    message = "Boundless does not report token detail counters; score values use an evenly spaced [0,1] scale." } }, Json) } };
    }

    private static string QuestionType(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;
    private static string QuestionId(int index) => "question-" + DecisionRequests.Index(index);
    private static string OptionId(int index) => "option-" + DecisionRequests.Index(index);
    private static DecisionInput Describe(string label, string? description) => new(string.IsNullOrEmpty(description) ? label : $"{label}: {description}");

    private static DecisionChoiceAnswer Choice(JsonElement answer, DecisionChoiceQuestion choice)
    {
        Probability(Property(answer, "confidence"));
        var probabilities = Distribution(Property(answer, "probabilities"), choice.Criteria.Keys);
        var selected = String(answer, "choice");
        if (selected is null || !probabilities.ContainsKey(selected)) throw new JsonException("Invalid Boundless selected choice.");
        return new() { Choice = selected, Probabilities = probabilities };
    }

    private static DecisionScoreAnswer Score(JsonElement answer, DecisionScoreQuestion score)
    {
        Probability(Property(answer, "confidence"));
        var probabilities = Distribution(Property(answer, "probabilities"), Enumerable.Range(0, score.Criteria.Count).Select(DecisionRequests.Index));
        return new() { Score = NumberInRange(Property(answer, "score"), score.Criteria.Count - 1), Probabilities = probabilities };
    }

    private static Dictionary<string, double> Distribution(JsonElement value, IEnumerable<string> keys)
    {
        var expected = keys.ToHashSet(StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Boundless decision distribution.");
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!expected.Contains(field.Name) || !result.TryAdd(field.Name, Probability(field.Value)))
                throw new JsonException("Invalid Boundless decision distribution key.");
        if (result.Count != expected.Count || Math.Abs(result.Values.Sum() - 1) > expected.Count * 0.00005 + 1e-9)
            throw new JsonException("Invalid Boundless decision distribution sum.");
        return result;
    }

    private static double Probability(JsonElement value) => NumberInRange(value, 1);
    private static double NumberInRange(JsonElement value, double max) => value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0 && number <= max
            ? number : throw new JsonException("Invalid Boundless decision value.");
    private static int Tokens(JsonElement usage, string name) => Property(usage, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var count) && count >= 0 ? count : throw new JsonException("Invalid Boundless token count.");
}
