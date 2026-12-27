using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class PerplexityProvider
{
    private static readonly HashSet<string> DecisionFields = new(StringComparer.OrdinalIgnoreCase) { "model", "state" };

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.PromptCacheKey is not null || request.PromptCacheOptions is not null || request.SafetyIdentifier is not null)
            throw new ProviderRequestException("Perplexity Decisions does not support prompt caching or safety_identifier.");
        if (request.Questions.Count > 0) DecisionRequests.Validate(request);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, DecisionFields);
        var questions = NativeQuestions(options);
        var mapped = request.Questions.Select((question, index) => (Key: "question-" + DecisionRequests.Index(index), Question: question)).ToArray();
        foreach (var (key, question) in mapped)
        {
            var native = new Dictionary<string, object?> { ["instructions"] = DecisionContent(Value(question.InstructionContent)) };
            switch (question)
            {
                case OpenAIDecisionPredicateQuestion: native["type"] = "noul"; break;
                case OpenAIDecisionChoiceQuestion choice:
                    native["type"] = "choice";
                    native["criteria"] = choice.Choices.Select((item, i) => (item, i)).ToDictionary(x => DecisionRequests.Index(x.i),
                        x => x.item.Description is { } description ? $"{x.item.Value.Value}: {description}" : x.item.Value.Value.ToString());
                    break;
                case OpenAIDecisionScoreQuestion score when score.Levels.Count <= 10:
                    native["type"] = "score";
                    native["criteria"] = score.Levels.Select(level => level.Description is { } description ? $"{level.Label}: {description}" : level.Label).ToArray();
                    break;
                default: throw new ProviderRequestException("Unsupported Perplexity decision question or rubric size.");
            }
            AddQuestion(questions, key, Value(native));
        }
        var (raw, input, output) = await RunDecisionsAsync(request.Model, DecisionContent(Value(request.Input)), questions, options, headers, ct);
        var answers = Property(raw, "answers");
        return new()
        {
            Model = String(raw, "model") ?? request.Model,
            Answers = mapped.Select(item => OpenAIAnswer(item.Question, Property(answers, item.Key))).ToArray(),
            Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = checked(input + output) },
            AdditionalProperties = new() { ["providerMetadata"] = Value(NativeMediaOptions.Metadata(Id, raw)) }
        };
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Questions.Count > 0) DecisionRequests.Validate(request, requiresInstructions: false);
        if (request.MaxOutputTokens is not null || request.Reasoning is not null)
            throw new ProviderRequestException("Perplexity Decisions does not support output-token or reasoning settings.");
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, DecisionFields);
        var questions = NativeQuestions(options);
        foreach (var (key, question) in request.Questions)
        {
            var fields = Fields(JsonSerializer.SerializeToElement(question, DecisionRequests.Json));
            if (question is DecisionBooleanQuestion) fields["type"] = Value("noul");
            if (question is DecisionBoxQuestion || question is DecisionScoreQuestion score && score.Criteria.Count() > 10)
                throw new ProviderRequestException("Unsupported Perplexity decision question or rubric size.");
            AddQuestion(questions, key, DecisionContent(Value(fields)));
        }
        var state = request.State is [DecisionJsonPart json] ? json.Value : DecisionContent(DecisionRequests.State(request));
        var (raw, input, output) = await RunDecisionsAsync(request.Model, state, questions, options, headers, ct);
        var answers = Property(raw, "answers");
        return DecisionResults.Sdk(Id, request.Model, raw, [], request.Questions.ToDictionary(pair => pair.Key,
            pair => SdkAnswer(pair.Value, Property(answers, pair.Key)), StringComparer.Ordinal), input, output);
    }

    private async Task<(JsonElement Raw, int Input, int Output)> RunDecisionsAsync(string model, JsonElement state, Dictionary<string, JsonElement> questions,
        Dictionary<string, JsonElement> options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (DecisionRate(model) is null) throw new ProviderRequestException("Unsupported Perplexity decision model.", 422);
        if (state.ValueKind is not (JsonValueKind.String or JsonValueKind.Array or JsonValueKind.Object) || questions.Count == 0)
            throw new ProviderRequestException("Perplexity Decisions requires state and at least one named question.");
        var locate = questions.Values.Any(question => String(question, "type") == "locate");
        var grounding = NativeMediaOptions.StringOption(options, "mode") == "web_grounding";
        if (grounding && questions.Count > 100 || locate && (questions.Count > 128 || state.ValueKind != JsonValueKind.String
            || grounding && WebUrl(state.GetString())
            || model is not ("pplx-decider-v1.3" or "pplx-decider-flash-v1.3" or "pplx-decider-latest" or "pplx-decider-flash-latest")))
            throw new ProviderRequestException("Locate requires text state and a Perplexity v1.3 model; grounded requests accept at most 100 questions.", 422);
        options["model"] = Value(model);
        options["state"] = state;
        options["questions"] = Value(questions);
        var raw = await SendAsync("v1/decisions", options, headers, ct);
        var answers = Property(raw, "answers");
        if (questions.Any(pair => String(pair.Value, "type") != String(Property(answers, pair.Key), "type")))
            throw new JsonException("Missing or mismatched Perplexity decision answer.");
        var (input, output) = DecisionResults.Usage(raw);
        return (raw, input, output);
    }

    internal static decimal? DecisionRate(string? model) => model switch
    {
        "pplx-decider-v1.3" or "pplx-decider-v1.2" or "pplx-decider-latest" or "guardian-1-decider" or "guardian-decider-latest" => .02m / 1_000_000m,
        "pplx-decider-flash-v1.3" or "pplx-decider-flash-v1.2" or "pplx-decider-flash-latest" => .01m / 1_000_000m,
        _ => null
    };

    internal static decimal? DecisionCost(string? model, JsonElement result)
    {
        var usage = Property(result, "usage");
        if (DecisionRate(model) is not { } rate || Integer(usage, "input_tokens") is not >= 0) return null;
        var tools = Property(usage, "tool_calls_details");
        return Integer(usage, "input_tokens") * rate + (Integer(Property(tools, "search_web"), "invocation") ?? 0) * .001m
            + (Integer(Property(tools, "fetch_url"), "invocation") ?? 0) * .0005m;
    }

    private static Dictionary<string, JsonElement> NativeQuestions(Dictionary<string, JsonElement> options)
    {
        if (!options.Remove("questions", out var raw)) return new(StringComparer.Ordinal);
        if (raw.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Native Perplexity questions must be an object.");
        var questions = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var question in raw.EnumerateObject()) AddQuestion(questions, question.Name, question.Value);
        return questions;
    }

    private static void AddQuestion(Dictionary<string, JsonElement> questions, string key, JsonElement value)
    {
        if (string.IsNullOrWhiteSpace(key) || String(value, "type") is not ("noul" or "score" or "choice" or "locate") || !questions.TryAdd(key, value))
            throw new ProviderRequestException("Perplexity Decisions requires unique names and supported question types.");
    }

    private static JsonElement DecisionContent(JsonElement value)
    {
        if (value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object)) return value;
        var node = JsonNode.Parse(value.GetRawText());
        Rewrite(node);
        return Value(node);

        static void Rewrite(JsonNode? node)
        {
            if (node is JsonArray array) foreach (var child in array) Rewrite(child);
            else if (node is JsonObject obj)
            {
                if (obj["type"] is JsonValue type && type.TryGetValue<string>(out var name) && name == "input_image")
                {
                    var url = (string?)obj["image_url"];
                    if (!InlineImage(url, false)) throw new ProviderRequestException("Perplexity Decisions requires inline PNG, JPEG, or WebP images.");
                    obj.Clear();
                    obj["type"] = "image_url";
                    obj["image_url"] = new JsonObject { ["url"] = url };
                }
                else foreach (var child in obj) Rewrite(child.Value);
            }
        }
    }

    private static OpenAIDecisionAnswer OpenAIAnswer(OpenAIDecisionQuestion question, JsonElement raw)
    {
        OpenAIDecisionAnswer answer = question switch
        {
            OpenAIDecisionPredicateQuestion => new OpenAIDecisionPredicateAnswer { Probability = Probability(raw, "noul") },
            OpenAIDecisionChoiceQuestion choice when int.TryParse(String(raw, "choice"), out var selected) && selected >= 0 && selected < choice.Choices.Count
                => new OpenAIDecisionChoiceAnswer { Choice = choice.Choices[selected].Value, Confidence = Probability(raw, "confidence"),
                    Probabilities = choice.Choices.Select((option, i) => new OpenAIDecisionChoiceProbability
                    { Value = option.Value, Probability = Probability(Property(raw, "probabilities"), DecisionRequests.Index(i)) }).ToArray() },
            OpenAIDecisionScoreQuestion score => new OpenAIDecisionScoreAnswer { Score = DecisionResults.Number(Property(raw, "score")), Confidence = Probability(raw, "confidence"),
                Probabilities = score.Levels.Select((level, i) => new OpenAIDecisionScoreProbability
                { Label = level.Label, Value = i, Probability = Probability(Property(raw, "probabilities"), DecisionRequests.Index(i)) }).ToArray() },
            _ => throw new JsonException("Invalid Perplexity decision answer.")
        };
        answer.Name = question.Name;
        return answer;
    }

    private static DecisionAnswer SdkAnswer(DecisionQuestion question, JsonElement raw) => question switch
    {
        DecisionBooleanQuestion => new DecisionBooleanAnswer { Probability = Probability(raw, "noul") },
        DecisionChoiceQuestion choice when String(raw, "choice") is { } selected && choice.Criteria.ContainsKey(selected) =>
            new DecisionChoiceAnswer { Choice = selected, Probabilities = choice.Criteria.Keys.ToDictionary(key => key, key => Probability(Property(raw, "probabilities"), key)) },
        DecisionScoreQuestion score => new DecisionScoreAnswer { Score = DecisionResults.Number(Property(raw, "score")),
            Probabilities = Enumerable.Range(0, score.Criteria.Count()).Select(DecisionRequests.Index)
                .ToDictionary(key => key, key => Probability(Property(raw, "probabilities"), key)) },
        _ => throw new JsonException("Invalid Perplexity decision answer.")
    };

    private static double Probability(JsonElement body, string field) => DecisionResults.Probability(Property(body, field));
}
