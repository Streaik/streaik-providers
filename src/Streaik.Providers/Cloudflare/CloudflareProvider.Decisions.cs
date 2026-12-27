using System.Globalization;
using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CloudflareProvider
{
    private static readonly HashSet<string> ReservedDecisionFields = new(StringComparer.OrdinalIgnoreCase)
    { "model", "state", "questions", "input", "stream", "safety_identifier", "prompt_cache_key", "prompt_cache_options" };

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendDecisionAsync(request, headers, ct);

    private async Task<DecisionResponse> SendDecisionAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct,
        OpenAIDecisionInput? nativeInput = null)
    {
        DecisionRequests.Validate(request);
        ValidateDecisionModel(request.Model);

        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, ReservedDecisionFields);
        var (state, images) = nativeInput is not null ? DecisionState(JsonSerializer.SerializeToElement(nativeInput, DecisionRequests.Json))
            : request.State is [DecisionJsonPart json] ? (json.Value, new List<string>()) : DecisionState(DecisionRequests.State(request));
        if (images.Count > 0 && payload.Keys.Any(key => key.Equals("images", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("Specify Cloudflare decision images either in state messages or providerOptions.cloudflare.images, not both.");

        var questions = request.Questions.ToDictionary(entry => entry.Key, entry =>
        {
            var question = entry.Value;
            object? criteria = question switch
            {
                DecisionBooleanQuestion { Criteria: { } booleanCriteria } => booleanCriteria,
                DecisionChoiceQuestion choice when choice.Criteria.Count >= 2 => choice.Criteria,
                DecisionScoreQuestion score when score.Criteria.Count >= 2 && score.Criteria.All(level => level is not null) => score.Criteria,
                _ => throw new ProviderRequestException($"Invalid Cloudflare decision criteria for '{entry.Key}'.")
            };
            var value = new Dictionary<string, object?>
            {
                ["type"] = question is DecisionBooleanQuestion ? "noul" : question.Type,
                ["instructions"] = question.Instructions?.Value ?? throw new ProviderRequestException($"Missing instructions for '{entry.Key}'.")
            };
            if (criteria is not null) value["criteria"] = criteria;
            return value;
        }, StringComparer.Ordinal);

        NativeMediaOptions.Set(payload, "model", DecisionSelector(request.Model));
        NativeMediaOptions.Set(payload, "state", state);
        NativeMediaOptions.Set(payload, "questions", questions);
        if (images.Count > 0) NativeMediaOptions.Set(payload, "images", images);

        using var client = CreateClient();
        var key = ApiKey();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, $"../run/{request.Model}", payload, NativeHttp.Bearer(key), headers, Json, ct);
        var safe = NativeMediaOptions.SafeResult(body, key);
        var root = DecisionRoot(safe);
        var native = Property(root, "answers");
        if (native.ValueKind != JsonValueKind.Object || native.EnumerateObject().Count() != request.Questions.Count)
            throw new JsonException("Cloudflare decision responses must answer each question exactly once.");

        var answers = request.Questions.ToDictionary(entry => entry.Key,
            entry => ReadDecisionAnswer(entry.Value, Property(native, entry.Key)), StringComparer.Ordinal);
        var usage = Property(root, "usage");
        var input = Count(usage, "input_tokens");
        var output = Count(usage, "output_tokens");
        return new()
        {
            Answers = answers,
            Usage = new() { InputTokens = input, OutputTokens = output },
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new()
            {
                Id = String(root, "id"),
                ModelId = request.Model,
                Timestamp = DateTimeOffset.UtcNow,
                Body = safe,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
            }
        };
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null)
            throw new ProviderRequestException("Cloudflare Decisions does not support safety identifiers or prompt cache controls.");

        var sdk = new DecisionRequest
        {
            Model = request.Model,
            ProviderOptions = NativeMediaOptions.Metadata(Id, NativeMediaOptions.Read(Id, request.AdditionalProperties, ReservedDecisionFields, legacyMetadata: true))
        };
        for (var index = 0; index < request.Questions.Count; index++)
        {
            var question = request.Questions[index];
            var instructions = new DecisionInput(JsonSerializer.SerializeToElement(question.InstructionContent, DecisionRequests.Json));
            sdk.Questions[QuestionId(index)] = question switch
            {
                OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion { Instructions = instructions },
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion
                {
                    Instructions = instructions,
                    Criteria = choice.Choices.Select((item, choiceIndex) =>
                            KeyValuePair.Create(OptionId(choiceIndex), (DecisionInput?)Describe(item.Value.Value.GetRawText(), item.Description)))
                        .ToDictionary()
                },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion
                {
                    Instructions = instructions,
                    Criteria = score.Levels.Select(level => (DecisionInput?)Describe(level.Label, level.Description)).ToArray()
                },
                _ => throw new ProviderRequestException("Unsupported Cloudflare decision question.")
            };
        }

        var result = await SendDecisionAsync(sdk, headers, ct, request.Input);
        var native = Property(DecisionRoot(result.ProviderMetadata![Id]), "answers");
        var answers = request.Questions.Select((question, index) =>
        {
            var id = QuestionId(index);
            var raw = Property(native, id);
            OpenAIDecisionAnswer mapped = (question, result.Answers[id]) switch
            {
                (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer predicate) => new OpenAIDecisionPredicateAnswer { Probability = predicate.Probability },
                (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer selected) => new OpenAIDecisionChoiceAnswer
                {
                    Choice = choice.Choices[OptionIndex(selected.Choice)].Value,
                    Confidence = Probability(Property(raw, "confidence")),
                    Probabilities = choice.Choices.Select((item, choiceIndex) => new OpenAIDecisionChoiceProbability
                    { Value = item.Value, Probability = selected.Probabilities![OptionId(choiceIndex)] }).ToArray()
                },
                (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer scored) => new OpenAIDecisionScoreAnswer
                {
                    Score = scored.Score / ScoreDenominator(score.Levels.Count),
                    Confidence = Probability(Property(raw, "confidence")),
                    Probabilities = score.Levels.Select((item, levelIndex) => new OpenAIDecisionScoreProbability
                    {
                        Label = item.Label,
                        Value = levelIndex / ScoreDenominator(score.Levels.Count),
                        Probability = scored.Probabilities![DecisionRequests.Index(levelIndex)]
                    })
                        .ToArray()
                },
                _ => throw new JsonException("Unexpected Cloudflare decision answer.")
            };
            mapped.Name = question.Name;
            return mapped;
        }).ToArray();

        var input = result.Usage!.InputTokens!.Value;
        var output = result.Usage.OutputTokens!.Value;
        if ((long)input + output > int.MaxValue) throw new JsonException("Invalid Cloudflare decision usage.");
        return new()
        {
            Model = request.Model,
            Answers = answers,
            Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = input + output },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, Json) }
        };
    }

    private static (JsonElement State, List<string> Images) DecisionState(JsonElement state)
    {
        var images = new List<string>();
        var texts = new List<string>();

        if (state.ValueKind == JsonValueKind.Array && state.GetArrayLength() > 0 && state.EnumerateArray().All(item => String(item, "role") == "user"))
        {
            foreach (var message in state.EnumerateArray())
            {
                var content = Property(message, "content");
                if (content.ValueKind == JsonValueKind.String) texts.Add(content.GetString()!);
                else if (content.ValueKind == JsonValueKind.Array) foreach (var part in content.EnumerateArray()) Collect(part);
                else throw new ProviderRequestException("Cloudflare decision messages require string or part-array content.");
            }
            return (JsonSerializer.SerializeToElement(string.Join("\n\n", texts.Where(text => !string.IsNullOrWhiteSpace(text))), Json), images);
        }
        return (state, images);

        void Collect(JsonElement part)
        {
            switch (String(part, "type"))
            {
                case "input_text" when String(part, "text") is { } text:
                    texts.Add(text);
                    break;
                case "input_image" when String(part, "image_url") is { } image:
                    ValidateImage(image);
                    images.Add(image);
                    break;
                case "image_url":
                    {
                        var image = Property(part, "image_url");
                        var url = image.ValueKind == JsonValueKind.String ? image.GetString() : String(image, "url");
                        if (url is null) throw new ProviderRequestException("Cloudflare decision image_url parts require an inline URL.");
                        ValidateImage(url);
                        images.Add(url);
                        break;
                    }
                case "input_audio" or "audio" or "input_video" or "video" or "input_file" or "file":
                    throw new ProviderRequestException("Cloudflare decision state currently supports only text and inline images.");
                default:
                    throw new ProviderRequestException("Unsupported Cloudflare decision state content part.");
            }
        }
    }

    private static DecisionAnswer ReadDecisionAnswer(DecisionQuestion question, JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object) throw new JsonException("Missing Cloudflare decision answer.");
        var type = String(answer, "type");
        if (type != (question is DecisionBooleanQuestion ? "noul" : question.Type))
            throw new JsonException("Cloudflare decision answer type does not match question type.");
        if (question is DecisionBooleanQuestion) return new DecisionBooleanAnswer { Probability = Probability(Property(answer, "noul")) };

        var probabilities = Property(answer, "probabilities");
        if (probabilities.ValueKind != JsonValueKind.Object) throw new JsonException("Missing Cloudflare decision probabilities.");
        var distribution = probabilities.EnumerateObject().ToDictionary(pair => pair.Name, pair => Probability(pair.Value), StringComparer.Ordinal);
        var expected = question is DecisionChoiceQuestion choice ? choice.Criteria.Keys
            : Enumerable.Range(0, ((DecisionScoreQuestion)question).Criteria.Count).Select(DecisionRequests.Index);
        if (!expected.ToHashSet(StringComparer.Ordinal).SetEquals(distribution.Keys))
            throw new JsonException("Unexpected Cloudflare decision probability keys.");

        if (question is DecisionChoiceQuestion)
            return String(answer, "choice") is { } selected && distribution.ContainsKey(selected)
                ? new DecisionChoiceAnswer { Choice = selected, Probabilities = distribution }
                : throw new JsonException("Invalid Cloudflare decision choice.");
        return new DecisionScoreAnswer { Score = NumberInRange(Property(answer, "score"), distribution.Count - 1), Probabilities = distribution };
    }

    private static JsonElement DecisionRoot(JsonElement body) => Property(body, "result").ValueKind == JsonValueKind.Object ? Property(body, "result") : body;
    private static int Count(JsonElement root, string name) => Property(root, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var count) && count >= 0 ? count : throw new JsonException("Invalid Cloudflare decision usage.");
    private static double Probability(JsonElement value) => NumberInRange(value, 1);
    private static double NumberInRange(JsonElement value, int max) => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
        && double.IsFinite(number) && number >= 0 && number <= max ? number : throw new JsonException("Invalid Cloudflare decision value.");
    private static string DecisionSelector(string model) => model[(model.LastIndexOf('/') + 1)..];
    private static string QuestionId(int index) => "question-" + DecisionRequests.Index(index);
    private static string OptionId(int index) => "option-" + DecisionRequests.Index(index);
    private static DecisionInput Describe(string label, string? description) => new(string.IsNullOrEmpty(description) ? label : $"{label}: {description}");
    private static double ScoreDenominator(int levels) => Math.Max(1, levels - 1);
    private static int OptionIndex(string optionId) => optionId.StartsWith("option-", StringComparison.Ordinal)
        && int.TryParse(optionId.AsSpan("option-".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            ? index : throw new JsonException("Invalid Cloudflare decision choice key.");

    private static void ValidateDecisionModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model) || !model.StartsWith("@cf/cloudflare/clef", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Cloudflare Decisions requires a Clef model (for example @cf/cloudflare/clef-2).");
    }

    private static void ValidateImage(string url)
    {
        var comma = url.IndexOf(',');
        if (comma <= 0 || !DecisionRequests.IsInlineImage(url))
            throw new ProviderRequestException("Cloudflare decision images must be inline base64 data URLs.");
        var prefix = url[..comma];
        if (!prefix.Equals("data:image/png;base64", StringComparison.OrdinalIgnoreCase)
            && !prefix.Equals("data:image/jpeg;base64", StringComparison.OrdinalIgnoreCase)
            && !prefix.Equals("data:image/webp;base64", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Cloudflare decision images must be PNG, JPEG, or WebP data URLs.");
    }
}
