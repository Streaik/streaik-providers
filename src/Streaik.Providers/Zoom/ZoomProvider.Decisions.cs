using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers.Zoom;

internal sealed partial class ZoomProvider : IDecisionsProvider
{
    private const string DecisionWarning = "Zoom meters output in questions, not output tokens. Missing token counters and missing confidence are reported as zero.";
    private static readonly HashSet<string> DecisionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "state", "questions", "stream", "safety_identifier", "safetyIdentifier", "prompt_cache_key", "prompt_cache_options" };

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var native = DecisionRequests.ToOpenAI(request, Id, out var rawInput, textAsMessage: true);
        var (result, body, upstream) = await DecideCoreAsync(native, rawInput, headers, ct);
        var answers = request.Questions.Zip(result.Answers).ToDictionary(pair => pair.First.Key,
            pair => OpenAICompatibleDecisions.MapAnswer(pair.First.Value, pair.Second), StringComparer.Ordinal);
        var response = Sdk(Id, result.Model, body, upstream, answers, result.Usage.InputTokens, result.Usage.OutputTokens,
            [new { type = "other", message = DecisionWarning }]);
        response.Response!.Id = RequiredString(body, "request_id");
        return response;
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await DecideCoreAsync(request, null, headers, ct)).Result;

    private async Task<(OpenAIDecisionResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> DecideCoreAsync(
        OpenAIDecisionRequest request, JsonElement? rawInput, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.Model is not ("zoom-decisions" or "zoom-decisions-pro") || request.Questions.Count > 10)
            throw new ProviderRequestException("Zoom Decisions requires a Zoom Decisions model and 1–10 questions.", 422);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null)
            throw new ProviderRequestException("Zoom Decisions does not support safety identifiers or prompt cache controls.", 422);

        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, DecisionControls, legacyMetadata: true);
        _ = OptionText(options, "reference_id");
        var images = options.GetValueOrDefault("enable_image_input");
        if (images.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
            throw new ProviderRequestException("Zoom enable_image_input must be a boolean.");
        ValidateDecisionInput(request.Input, images.ValueKind == JsonValueKind.True);

        var preserveNames = request.Questions.All(question => !string.IsNullOrWhiteSpace(question.Name))
            && request.Questions.Select(question => question.Name).Distinct(StringComparer.Ordinal).Count() == request.Questions.Count;
        var names = request.Questions.Select((question, i) => preserveNames ? question.Name! : "question-" + DecisionRequests.Index(i)).ToArray();
        var questions = new JsonArray();
        foreach (var (question, name) in request.Questions.Zip(names))
        {
            if (question is OpenAIDecisionChoiceQuestion choice && (choice.Choices.Count < 2
                || choice.Choices.Any(option => string.IsNullOrWhiteSpace(ZoomChoiceKey(option.Value.Value)))
                || choice.Choices.Select(option => ZoomChoiceKey(option.Value.Value)).Distinct(StringComparer.Ordinal).Count() != choice.Choices.Count)
                || question is OpenAIDecisionScoreQuestion { Levels.Count: < 2 })
                throw new ProviderRequestException("Zoom requires at least two unique choice values or score levels.");
            var item = JsonSerializer.SerializeToNode(question, DecisionRequests.Json)!.AsObject();
            item["name"] = name;
            questions.Add(item);
        }

        var payload = new Dictionary<string, object>(options.Count + 3, StringComparer.Ordinal);
        foreach (var (name, value) in options) payload.Add(name, value);
        payload.Add("model", request.Model);
        payload.Add("input", rawInput ?? JsonSerializer.SerializeToElement(request.Input, DecisionRequests.Json));
        payload.Add("questions", questions);
        var (body, upstream) = await SendAsync("decisions/decide", payload, headers, ct, decisions: true);
        var requestId = RequiredString(body, "request_id");
        if (RequiredModel(body) != request.Model) throw new JsonException("Zoom returned a different Decisions model.");
        var rawAnswers = Property(body, "answers");
        if (rawAnswers.ValueKind != JsonValueKind.Array || rawAnswers.GetArrayLength() != names.Length)
            throw new JsonException("Zoom must return one ordered answer per question.");
        var answers = rawAnswers.EnumerateArray().Select((raw, i) => MapAnswer(raw, request.Questions[i], names[i])).ToArray();
        var usage = Property(body, "usage");
        if (String(usage, "unit_type") != "tokens" || NonnegativeInteger(usage, "output_units") != names.Length)
            throw new JsonException("Zoom Decisions must report input tokens and the submitted question count.");
        var input = NonnegativeInteger(usage, "input_units");
        var details = Property(usage, "details");
        var cached = Property(details, "cached_input_tokens").ValueKind == JsonValueKind.Undefined ? 0 : NonnegativeInteger(details, "cached_input_tokens");
        if (cached > input) throw new JsonException("Zoom returned more cached tokens than total input tokens.");

        return (new OpenAIDecisionResponse
        {
            Model = request.Model, Answers = answers,
            Usage = new() { InputTokens = input, OutputTokens = 0, TotalTokens = input, InputTokensDetails = new() { CachedTokens = cached } },
            AdditionalProperties = new()
            {
                ["request_id"] = JsonSerializer.SerializeToElement(requestId),
                ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, body)),
                ["warnings"] = JsonSerializer.SerializeToElement(new[] { new { type = "other", message = DecisionWarning } })
            }
        }, body, upstream);
    }

    private static void ValidateDecisionInput(OpenAIDecisionInput input, bool allowImages)
    {
        if (input.Text is { } text)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Zoom Decisions requires nonempty input.");
            return;
        }
        if (input.Items is not { Count: > 0 }) throw new ProviderRequestException("Zoom Decisions requires nonempty input.");
        foreach (var item in input.Items)
        {
            if (item is not OpenAIDecisionInputMessage message) throw new ProviderRequestException("Zoom Decisions accepts message input only.", 422);
            if (message.Content.Text is { } plain && string.IsNullOrWhiteSpace(plain)
                || message.Content.Parts?.OfType<OpenAIDecisionInputText>().Any(part => string.IsNullOrWhiteSpace(part.Text)) == true)
                throw new ProviderRequestException("Zoom Decisions requires nonempty text input.");
            if (message.Content.Parts?.OfType<OpenAIDecisionInputImage>().Any(image =>
                !allowImages || !DecisionRequests.IsInlineImage(image.ImageUrl)) == true)
                throw new ProviderRequestException("Zoom Decisions requires inline images and enable_image_input: true.", 422);
        }
    }

    private static OpenAIDecisionAnswer MapAnswer(JsonElement raw, OpenAIDecisionQuestion question, string name)
    {
        var type = String(raw, "type");
        if (String(raw, "name") != name || type != "refusal" && type != question.Type)
            throw new JsonException("Zoom decision answer names and types must match in order.");
        OpenAIDecisionAnswer answer = type == "refusal" ? new OpenAIDecisionRefusalAnswer() : question switch
        {
            OpenAIDecisionPredicateQuestion => new OpenAIDecisionPredicateAnswer { Probability = Probability(Property(raw, "probability")) },
            OpenAIDecisionChoiceQuestion choice => MapChoice(raw, choice),
            OpenAIDecisionScoreQuestion score => MapScore(raw, score),
            _ => throw new JsonException("Unknown Zoom decision answer type.")
        };
        answer.Name = question.Name;
        return answer;
    }

    private static OpenAIDecisionChoiceAnswer MapChoice(JsonElement raw, OpenAIDecisionChoiceQuestion question)
    {
        var choices = question.Choices.ToDictionary(choice => ZoomChoiceKey(choice.Value.Value), choice => choice.Value, StringComparer.Ordinal);
        var selected = ZoomChoiceKey(Property(raw, "choice"));
        var distribution = Distribution(ProbabilityItems(raw).Select(item =>
            (ZoomChoiceKey(Property(item, "value")), Probability(Property(item, "probability")))), choices.Keys);
        if (!choices.TryGetValue(selected, out var value) || distribution[selected] + 1e-6 < distribution.Values.Max())
            throw new JsonException("Invalid Zoom selected choice.");
        return new() { Choice = value, Confidence = Confidence(raw), Probabilities = distribution.Select(pair =>
            new OpenAIDecisionChoiceProbability { Value = choices[pair.Key], Probability = pair.Value }).ToArray() };
    }

    private static OpenAIDecisionScoreAnswer MapScore(JsonElement raw, OpenAIDecisionScoreQuestion question)
    {
        var indices = Enumerable.Range(0, question.Levels.Count).ToDictionary(DecisionRequests.Index);
        var distribution = Distribution(ProbabilityItems(raw).Select(item =>
        {
            var value = Number(Property(item, "value"));
            if (value < 0 || value >= question.Levels.Count || value != Math.Truncate(value)) throw new JsonException("Invalid Zoom score index.");
            var index = (int)value;
            if (item.TryGetProperty("label", out _) && String(item, "label") != question.Levels[index].Label)
                throw new JsonException("Invalid Zoom score level.");
            return (DecisionRequests.Index(index), Probability(Property(item, "probability")));
        }), indices.Keys);
        var score = Number(Property(raw, "score"));
        if (Math.Abs(score - distribution.Sum(item => indices[item.Key] * item.Value)) > 1e-6)
            throw new JsonException("Zoom score must equal its weighted level position.");
        var max = question.Levels.Count - 1d;
        return new() { Score = score / max, Confidence = Confidence(raw), Probabilities = distribution.Select(item =>
            new OpenAIDecisionScoreProbability { Label = question.Levels[indices[item.Key]].Label, Value = indices[item.Key] / max, Probability = item.Value }).ToArray() };
    }

    private static JsonElement.ArrayEnumerator ProbabilityItems(JsonElement raw)
        => Property(raw, "probabilities") is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray()
            : throw new JsonException("Zoom omitted decision probabilities.");

    private static double Confidence(JsonElement raw) => raw.TryGetProperty("confidence", out var value) ? Probability(value) : 0;
    private static string ZoomChoiceKey(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!, JsonValueKind.True => "true", JsonValueKind.False => "false",
        _ => throw new JsonException("Zoom choice values must be strings or Booleans.")
    };
}
