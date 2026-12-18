using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class HuggingFaceProvider : IDecisionsProvider
{
    private static readonly HashSet<string> DecisionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "state", "input", "questions", "stream", "safety_identifier", "safetyIdentifier", "prompt_cache_key", "prompt_cache_options" };

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        var state = StateText(DecisionRequests.State(request, allowImages: false));
        var fields = ReadScoped(Id, request.ProviderOptions, DecisionControls);
        Set(fields, "model", request.Model);
        Set(fields, "state", state);
        Set(fields, "questions", request.Questions.ToDictionary(entry => entry.Key, entry => QuestionBody(entry.Value), StringComparer.Ordinal));
        return await SendSystemOneAsync(request.Model, request.Questions, fields, headers, ct);
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null)
            throw new ProviderRequestException("Hugging Face System One does not support safety identifiers or prompt cache options.");

        var fields = Read(Id, request.AdditionalProperties, DecisionControls);
        var native = new Dictionary<string, DecisionQuestion>(StringComparer.Ordinal);
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            native[QuestionId(i)] = question switch
            {
                OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion(),
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion
                {
                    Criteria = choice.Choices.Select((option, j) =>
                            KeyValuePair.Create(OptionId(j), (DecisionInput?)new DecisionInput(Describe(option.Value.Value.GetRawText(), option.Description))))
                        .ToDictionary(StringComparer.Ordinal)
                },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion
                {
                    Criteria = score.Levels.Select(level => (DecisionInput?)new DecisionInput(Describe(level.Label, level.Description))).ToArray()
                },
                _ => throw new ProviderRequestException("Unsupported Hugging Face decision question.")
            };
            native[QuestionId(i)].Instructions = new DecisionInput(Instructions(question.InstructionContent));
        }

        Set(fields, "model", request.Model);
        Set(fields, "state", OpenAIState(request.Input));
        Set(fields, "questions", native.ToDictionary(entry => entry.Key, entry => QuestionBody(entry.Value), StringComparer.Ordinal));

        var result = await SendSystemOneAsync(request.Model, native, fields, headers, ct);
        var raw = result.ProviderMetadata![Id];
        var answers = new List<OpenAIDecisionAnswer>(request.Questions.Count);
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            var nativeId = QuestionId(i);
            var answer = result.Answers[nativeId];
            var original = Streaik.Providers.Decisions.DecisionResults.Property(Streaik.Providers.Decisions.DecisionResults.Property(raw, "answers"), nativeId);
            OpenAIDecisionAnswer mapped = (question, answer) switch
            {
                (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer boolean) => new OpenAIDecisionPredicateAnswer { Probability = boolean.Probability },
                (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer selected) => new OpenAIDecisionChoiceAnswer
                {
                    Choice = choice.Choices[Enumerable.Range(0, choice.Choices.Count).Single(index => OptionId(index) == selected.Choice)].Value,
                    Confidence = Probability(Streaik.Providers.Decisions.DecisionResults.Property(original, "confidence")),
                    Probabilities = choice.Choices.Select((option, index) => new OpenAIDecisionChoiceProbability
                        { Value = option.Value, Probability = selected.Probabilities![OptionId(index)] }).ToArray()
                },
                (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer scored) => new OpenAIDecisionScoreAnswer
                {
                    Score = scored.Score,
                    Confidence = Probability(Streaik.Providers.Decisions.DecisionResults.Property(original, "confidence")),
                    Probabilities = score.Levels.Select((level, index) => new OpenAIDecisionScoreProbability
                        { Label = level.Label, Value = index, Probability = scored.Probabilities![DecisionRequests.Index(index)] }).ToArray()
                },
                _ => throw new JsonException("Unexpected Hugging Face decision answer type.")
            };
            mapped.Name = question.Name;
            answers.Add(mapped);
        }

        var input = result.Usage?.InputTokens ?? 0;
        var output = result.Usage?.OutputTokens ?? 0;
        if (input > int.MaxValue - output) throw new JsonException("Invalid Hugging Face decision usage totals.");
        return new()
        {
            Model = Streaik.Providers.Decisions.DecisionResults.String(raw, "model") ?? request.Model,
            Answers = answers,
            Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = input + output },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, Json) }
        };
    }

    private async Task<DecisionResponse> SendSystemOneAsync(string model, IReadOnlyDictionary<string, DecisionQuestion> questions,
        Dictionary<string, JsonElement> payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = RequiredKey(credentials, Id);
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "v1/systemone", payload, ChatAuth(), headers, Json, ct);
        var answersNode = Streaik.Providers.Decisions.DecisionResults.Property(raw, "answers");
        if (answersNode.ValueKind != JsonValueKind.Object || answersNode.EnumerateObject().Count() != questions.Count
            || answersNode.EnumerateObject().Select(answer => answer.Name).Distinct(StringComparer.Ordinal).Count() != questions.Count)
            throw new JsonException("Hugging Face decisions must return one answer per question.");
        var answers = questions.ToDictionary(entry => entry.Key, entry => ReadAnswer(Streaik.Providers.Decisions.DecisionResults.Property(answersNode, entry.Key), entry.Value), StringComparer.Ordinal);
        var (input, output) = Usage(raw);
        return Sdk(Id, Streaik.Providers.Decisions.DecisionResults.String(raw, "model") ?? model, SafeResult(raw, key), NativeHttp.SafeResponseMetadataHeaders(upstream), answers, input, output);
    }

    private static string StateText(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())) return value.GetString()!;
        if (value.ValueKind != JsonValueKind.Array) throw new ProviderRequestException("Hugging Face System One requires text decision state.");
        var parts = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                parts.Add(item.GetString()!);
                continue;
            }
            var content = Streaik.Providers.Decisions.DecisionResults.Property(item, "content");
            if (content.ValueKind == JsonValueKind.String)
            {
                parts.Add(content.GetString()!);
                continue;
            }
            if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    if (Streaik.Providers.Decisions.DecisionResults.String(part, "type") != "input_text" 
                        || Streaik.Providers.Decisions.DecisionResults.String(part, "text") is not { } text)
                        throw new ProviderRequestException("Hugging Face System One state supports text parts only.");
                    parts.Add(text);
                }
                continue;
            }
            throw new ProviderRequestException("Hugging Face System One requires text decision state.");
        }
        var state = string.Join("\n\n", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        return state.Length > 0 ? state : throw new ProviderRequestException("Hugging Face System One requires nonempty text decision state.");
    }

    private static string OpenAIState(OpenAIDecisionInput input)
    {
        if (input.Text is { Length: > 0 } text) return text;
        var parts = new List<string>();
        foreach (var item in input.Items ?? [])
        {
            if (item is not OpenAIDecisionInputMessage message)
                throw new ProviderRequestException("Hugging Face System One only supports message-based decision input.");
            if (message.Content.Text is { } content)
            {
                parts.Add(content);
                continue;
            }
            foreach (var part in message.Content.Parts ?? [])
                parts.Add(part switch
                {
                    OpenAIDecisionInputText value => value.Text,
                    OpenAIDecisionOutputText value => value.Text,
                    OpenAIDecisionInputJson value => value.Data.GetRawText(),
                    OpenAIDecisionInputImage => throw new ProviderRequestException("Hugging Face System One does not support decision image inputs."),
                    _ => throw new ProviderRequestException("Unsupported Hugging Face decision content part.")
                });
        }
        var state = string.Join("\n\n", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        return state.Length > 0 ? state : throw new ProviderRequestException("Hugging Face System One requires nonempty text decision input.");
    }

    private static Dictionary<string, object> QuestionBody(DecisionQuestion question)
    {
        var fields = new Dictionary<string, object> { ["type"] = NativeType(question), ["instructions"] = question.Instructions?.Value
            ?? throw new ProviderRequestException("Hugging Face decisions require question instructions.") };
        switch (question)
        {
            case DecisionBooleanQuestion { Criteria: null }: break;
            case DecisionBooleanQuestion { Criteria: { } criteria }: fields["criteria"] = criteria; break;
            case DecisionChoiceQuestion choice when choice.Criteria.Count > 0 && choice.Criteria.Keys.All(id => !string.IsNullOrWhiteSpace(id)):
                fields["criteria"] = choice.Criteria.ToDictionary(item => item.Key, item => DecisionText(item.Value));
                break;
            case DecisionScoreQuestion score when score.Criteria.Count >= 2 && score.Criteria.All(level => level is not null):
                fields["criteria"] = score.Criteria.Select(level => DecisionText(level)).ToArray();
                break;
            default: throw new ProviderRequestException("Invalid Hugging Face decision criteria.");
        }
        return fields;
    }

    private static DecisionAnswer ReadAnswer(JsonElement reply, DecisionQuestion question)
    {
        if (Streaik.Providers.Decisions.DecisionResults.String(reply, "type") != NativeType(question)) throw new JsonException("Hugging Face decision answer type does not match its question.");
        switch (question)
        {
            case DecisionBooleanQuestion:
                return new DecisionBooleanAnswer { Probability = Probability(Streaik.Providers.Decisions.DecisionResults.Property(reply, "noul")) };
            case DecisionChoiceQuestion choice:
                _ = Probability(Streaik.Providers.Decisions.DecisionResults.Property(reply, "confidence"));
                var probabilities = Distribution(reply, choice.Criteria.Keys);
                var selected = Streaik.Providers.Decisions.DecisionResults.String(reply, "choice");
                if (selected is null || !probabilities.TryGetValue(selected, out var confidence) || confidence + 1e-6 < probabilities.Values.Max())
                    throw new JsonException("Invalid Hugging Face decision choice.");
                return new DecisionChoiceAnswer { Choice = selected, Probabilities = probabilities };
            case DecisionScoreQuestion score:
                _ = Probability(Streaik.Providers.Decisions.DecisionResults.Property(reply, "confidence"));
                var keys = Enumerable.Range(0, score.Criteria.Count).Select(DecisionRequests.Index).ToArray();
                var values = Distribution(reply, keys);
                var weighted = Number(Streaik.Providers.Decisions.DecisionResults.Property(reply, "score"));
                if (weighted < 0 || weighted > keys.Length - 1 || Math.Abs(weighted - keys.Select((key, index) => index * values[key]).Sum()) > 1e-6)
                    throw new JsonException("Invalid Hugging Face weighted score.");
                return new DecisionScoreAnswer { Score = weighted, Probabilities = values };
            default:
                throw new JsonException("Unsupported Hugging Face decision answer.");
        }
    }

    private static Dictionary<string, double> Distribution(JsonElement reply, IEnumerable<string> keys)
        => Streaik.Providers.Decisions.DecisionResults.Property(reply, "probabilities") is { ValueKind: JsonValueKind.Object } map
            ? DecisionResults.Distribution(map.EnumerateObject().Select(pair => (pair.Name, Probability(pair.Value))), keys)
            : throw new JsonException("Hugging Face decision probabilities must be an object.");

    private static string Instructions(OpenAIDecisionQuestionInstructions content)
    {
        if (content.Text is { Length: > 0 } text) return text;
        if (content.Parts is null || !content.Parts.Any() || content.Parts.Any(part => part is not OpenAIDecisionInputText))
            throw new ProviderRequestException("Hugging Face decision instructions must be text.");
        var merged = string.Join("\n\n", content.Parts.Cast<OpenAIDecisionInputText>().Select(part => part.Text));
        return merged.Length > 0 ? merged : throw new ProviderRequestException("Hugging Face decision instructions must be text.");
    }

    private static string DecisionText(DecisionInput? input)
        => input is null ? "" : input.Value.ValueKind == JsonValueKind.String ? input.Value.GetString()! : input.Value.GetRawText();

    private static string NativeType(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;
    private static string QuestionId(int index) => "question-" + DecisionRequests.Index(index);
    private static string OptionId(int index) => "option-" + DecisionRequests.Index(index);
    private static string Describe(string label, string? description) => string.IsNullOrWhiteSpace(description) ? label : $"{label}: {description}";
}
