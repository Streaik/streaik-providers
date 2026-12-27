using System.Globalization;
using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.NaceAI;

internal sealed partial class NaceAIProvider
{
    private static readonly HashSet<string> DecisionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "state", "input", "images", "questions", "stream", "reasoning", "max_output_tokens", "safety_identifier", "prompt_cache_key", "prompt_cache_options" };

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendDecisionAsync(request, headers, ct);

    private async Task<DecisionResponse> SendDecisionAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct,
        OpenAIDecisionInput? nativeInput = null)
    {
        DecisionRequests.Validate(request);
        if (request.Questions.Count > 512 || DocumentModels.ContainsKey(request.Model) || request.Model.Equals(Browser, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Select a NaceAI decision model and submit at most 512 questions.");
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, DecisionControls);
        var questions = request.Questions.ToDictionary(entry => entry.Key, entry =>
        {
            var question = entry.Value;
            object? criteria = question switch
            {
                DecisionBooleanQuestion boolean => boolean.Criteria,
                DecisionChoiceQuestion choice when choice.Criteria.Count >= 2 => choice.Criteria,
                DecisionScoreQuestion score when score.Criteria.Count >= 2 && score.Criteria.All(level => level is not null) => score.Criteria,
                _ => throw new ProviderRequestException($"Invalid NaceAI criteria for '{entry.Key}'.", 422)
            };
            var value = new Dictionary<string, object?> { ["type"] = question is DecisionBooleanQuestion ? "noul" : question.Type,
                ["instructions"] = question.Instructions };
            if (criteria is not null) value["criteria"] = criteria;
            return value;
        }, StringComparer.Ordinal);

        var imageModel = request.Model.Equals("drex-max", StringComparison.OrdinalIgnoreCase);
        var (state, images) = nativeInput is not null ? DecisionState(JsonSerializer.SerializeToElement(nativeInput, Json))
            : request.State is [DecisionJsonPart json] ? (json.Value, new List<string>()) : DecisionState(DecisionRequests.State(request, allowImages: imageModel));
        if (images.Count > 8 || images.Count > 0 && !imageModel)
            throw new ProviderRequestException("Only Drex Max accepts images, with at most eight images per request.");
        foreach (var image in images)
        {
            var comma = image.IndexOf(',');
            if (comma is < 12 or > 32 || image[..comma].ToLowerInvariant() is not ("data:image/png;base64" or "data:image/jpeg;base64" or "data:image/webp;base64")
                || !System.Buffers.Text.Base64.IsValid(image.AsSpan(comma + 1), out var bytes) || bytes is <= 0 or > 10 * 1024 * 1024)
                throw new ProviderRequestException("NaceAI Decisions requires inline PNG, JPEG or WebP images of at most 10 MiB.");
        }
        NativeMediaOptions.Set(options, "model", request.Model);
        NativeMediaOptions.Set(options, "state", state);
        NativeMediaOptions.Set(options, "questions", questions);
        if (images.Count > 0) NativeMediaOptions.Set(options, "images", images);
        var (raw, upstreamHeaders) = await SendJsonAsync(HttpMethod.Post, "v1/systemone", options, headers, ct);
        var body = Safe(raw);
        var answers = Property(body, "answers");
        if (answers.ValueKind != JsonValueKind.Object || answers.EnumerateObject().Count() != questions.Count) throw new JsonException("Invalid NaceAI decisions.");
        var mapped = request.Questions.ToDictionary(entry => entry.Key, entry => ReadAnswer(entry.Value, Property(answers, entry.Key)), StringComparer.Ordinal);
        var usage = Property(body, "usage");
        return new() { Answers = mapped, Warnings = [], Usage = new() { InputTokens = Count(usage, "input_tokens"), OutputTokens = Count(usage, "output_tokens") },
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body), Response = new() { ModelId = request.Model, Timestamp = DateTimeOffset.UtcNow,
                Id = upstreamHeaders.GetValueOrDefault("x-request-id"), Headers = upstreamHeaders.ToDictionary(pair => pair.Key, pair => (string?)pair.Value), Body = body } };
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null)
            throw new ProviderRequestException("NaceAI does not support safety identifiers or prompt cache controls.", 422);
        var sdk = new DecisionRequest { Model = request.Model,
            ProviderOptions = NativeMediaOptions.Metadata(Id, NativeMediaOptions.Read(Id, request.AdditionalProperties, DecisionControls, legacyMetadata: true)) };
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            var instructions = new DecisionInput(JsonSerializer.SerializeToElement(question.InstructionContent, Json));
            sdk.Questions[QuestionId(i)] = question switch
            {
                OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion { Instructions = instructions },
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion { Instructions = instructions,
                    Criteria = choice.Choices.Select((item, index) => KeyValuePair.Create(OptionId(index), (DecisionInput?)Describe(item.Value.Value.GetRawText(), item.Description))).ToDictionary() },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion { Instructions = instructions,
                    Criteria = score.Levels.Select(level => (DecisionInput?)Describe(level.Label, level.Description)).ToArray() },
                _ => throw new ProviderRequestException("Unsupported NaceAI decision question.", 422)
            };
        }
        var result = await SendDecisionAsync(sdk, headers, ct, request.Input);
        var rawAnswers = Property(result.ProviderMetadata![Id], "answers");
        var answers = request.Questions.Select((question, i) =>
        {
            var id = QuestionId(i);
            var raw = Property(rawAnswers, id);
            OpenAIDecisionAnswer answer = (question, result.Answers[id]) switch
            {
                (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer predicate) => new OpenAIDecisionPredicateAnswer { Probability = predicate.Probability },
                (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer selected) => new OpenAIDecisionChoiceAnswer
                {
                    Choice = choice.Choices[int.Parse(selected.Choice["option-".Length..], CultureInfo.InvariantCulture)].Value,
                    Confidence = Probability(Property(raw, "confidence")), Probabilities = choice.Choices.Select((item, index) => new OpenAIDecisionChoiceProbability
                    { Value = item.Value, Probability = selected.Probabilities![OptionId(index)] }).ToArray()
                },
                (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer scored) => new OpenAIDecisionScoreAnswer
                {
                    Score = scored.Score / (score.Levels.Count - 1d), Confidence = Probability(Property(raw, "confidence")),
                    Probabilities = score.Levels.Select((item, index) => new OpenAIDecisionScoreProbability
                    { Label = item.Label, Value = index / (score.Levels.Count - 1d), Probability = scored.Probabilities![DecisionRequests.Index(index)] }).ToArray()
                },
                _ => throw new JsonException("Unexpected NaceAI decision answer.")
            };
            answer.Name = question.Name;
            return answer;
        }).ToArray();
        var input = result.Usage!.InputTokens!.Value;
        var output = result.Usage.OutputTokens!.Value;
        if ((long)input + output > int.MaxValue) throw new JsonException("Invalid NaceAI decision usage.");
        return new() { Model = request.Model, Answers = answers, Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = input + output },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, Json) } };
    }

    private static (JsonElement State, List<string> Images) DecisionState(JsonElement state)
    {
        var images = new List<string>();
        var texts = new List<string>();
        static bool Part(JsonElement value) => String(value, "type") is "input_text" or "input_image" or "image_url";
        if (state.ValueKind == JsonValueKind.Array && state.GetArrayLength() > 0 && state.EnumerateArray().All(item => String(item, "role") == "user"))
        {
            foreach (var message in state.EnumerateArray())
            {
                var content = Property(message, "content");
                if (content.ValueKind == JsonValueKind.String) texts.Add(content.GetString()!);
                else if (content.ValueKind == JsonValueKind.Array) foreach (var item in content.EnumerateArray()) Collect(item);
                else throw new ProviderRequestException("NaceAI decision messages require text or image content.");
            }
        }
        else if (Part(state)) Collect(state);
        else if (state.ValueKind == JsonValueKind.Array && state.EnumerateArray().Any(Part))
        {
            foreach (var item in state.EnumerateArray())
                if (Part(item)) Collect(item);
                else texts.Add(item.ValueKind == JsonValueKind.String ? item.GetString()! : item.GetRawText());
        }
        else return (state, images);
        if (texts.All(string.IsNullOrWhiteSpace)) throw new ProviderRequestException("NaceAI Decisions requires text alongside images.");
        return (JsonSerializer.SerializeToElement(string.Join("\n\n", texts), Json), images);

        void Collect(JsonElement value)
        {
            switch (String(value, "type"))
            {
                case "input_text" when String(value, "text") is { } text: texts.Add(text); break;
                case "input_image" when String(value, "image_url") is { } url: images.Add(url); break;
                case "image_url" when String(Property(value, "image_url"), "url") is { } url: images.Add(url); break;
                default: throw new ProviderRequestException("Unsupported NaceAI decision content.");
            }
        }
    }

    private static DecisionAnswer ReadAnswer(DecisionQuestion question, JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object) throw new JsonException("Missing NaceAI decision answer.");
        if (question is DecisionBooleanQuestion) return new DecisionBooleanAnswer { Probability = Probability(Property(answer, "noul")) };
        var probabilities = Property(answer, "probabilities");
        if (probabilities.ValueKind != JsonValueKind.Object) throw new JsonException("Missing NaceAI decision probabilities.");
        var distribution = probabilities.EnumerateObject().ToDictionary(pair => pair.Name, pair => Probability(pair.Value), StringComparer.Ordinal);
        var expected = question is DecisionChoiceQuestion choice ? choice.Criteria.Keys
            : Enumerable.Range(0, ((DecisionScoreQuestion)question).Criteria.Count).Select(DecisionRequests.Index);
        if (!expected.ToHashSet(StringComparer.Ordinal).SetEquals(distribution.Keys)) throw new JsonException("Unexpected NaceAI decision probabilities.");
        if (question is DecisionChoiceQuestion)
            return String(answer, "choice") is { } selected && distribution.ContainsKey(selected) ? new DecisionChoiceAnswer { Choice = selected, Probabilities = distribution }
                : throw new JsonException("Invalid NaceAI decision choice.");
        return new DecisionScoreAnswer { Score = NumberInRange(Property(answer, "score"), distribution.Count - 1), Probabilities = distribution };
    }

    private static double Probability(JsonElement value) => NumberInRange(value, 1);
    private static double NumberInRange(JsonElement value, int max) => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
        && double.IsFinite(number) && number >= 0 && number <= max ? number : throw new JsonException("Invalid NaceAI decision value.");
    private static string QuestionId(int index) => "question-" + DecisionRequests.Index(index);
    private static string OptionId(int index) => "option-" + DecisionRequests.Index(index);
    private static DecisionInput Describe(string label, string? description) => new(string.IsNullOrEmpty(description) ? label : $"{label}: {description}");
}
