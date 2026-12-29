using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;
using static Streaik.Providers.Decisions.DecisionRequests;

namespace Streaik.Providers;

internal sealed partial class NanoGPTProvider : IDecisionsProvider
{
    private static readonly HashSet<string> DecisionControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "state", "questions", "input", "stream", "safety_identifier", "prompt_cache_key", "prompt_cache_options" };

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        var state = request.State is [DecisionJsonPart json] ? json.Value
            : JsonSerializer.SerializeToElement(DecisionState(DecisionRequests.OpenAIInput(request.State)), Json);
        var options = DecisionRequests.Options(request, Id).ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal);
        return SendDecisionAsync(request, state, options, headers, ct);
    }

    private async Task<DecisionResponse> SendDecisionAsync(DecisionRequest request, JsonElement state,
        Dictionary<string, JsonElement> options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (state.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) throw new ProviderRequestException("NanoGPT decision state cannot be null.");
        var questions = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (id, question) in request.Questions)
        {
            var native = new Dictionary<string, object?> { ["type"] = QuestionType(question), ["instructions"] = question.Instructions };
            switch (question)
            {
                case DecisionBooleanQuestion { Criteria: { } criteria }: native["criteria"] = criteria; break;
                case DecisionChoiceQuestion choice: native["criteria"] = choice.Criteria; break;
                case DecisionScoreQuestion { Criteria.Count: >= 2 and <= 10 } score: native["criteria"] = score.Criteria; break;
                case DecisionScoreQuestion: throw new ProviderRequestException("NanoGPT score questions require 2 to 10 ordered criteria.");
            }
            questions.Add(id, native);
        }
        if (options.Keys.Any(DecisionControls.Contains)) throw new ProviderRequestException("NanoGPT decision options cannot override request fields or enable streaming.");
        var payload = options.ToDictionary(x => x.Key, x => (object)x.Value, StringComparer.Ordinal);
        payload["model"] = request.Model;
        payload["state"] = state;
        payload["questions"] = questions;
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "v1/decisions", payload, Bearer(key), headers, Json, ct);
        var body = NativeMediaOptions.SafeResult(raw, key);
        var nativeAnswers = DecisionResults.Property(body, "answers");
        if (nativeAnswers.ValueKind != JsonValueKind.Object || nativeAnswers.EnumerateObject().Count() != questions.Count
            || nativeAnswers.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != questions.Count)
            throw new JsonException("NanoGPT must answer each decision question exactly once.");
        var answers = request.Questions.ToDictionary(x => x.Key, x => ReadDecisionAnswer(x.Value, DecisionResults.Property(nativeAnswers, x.Key)), StringComparer.Ordinal);
        var (input, output) = Usage(body);
        if (string.IsNullOrWhiteSpace(DecisionResults.String(body, "id"))) throw new JsonException("NanoGPT decision response requires an ID.");
        return Sdk(Id, RequiredModel(body), body, NativeHttp.SafeResponseMetadataHeaders(upstream), answers, input, output);
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null)
            throw new ProviderRequestException("NanoGPT Decisions does not support safety identifiers or prompt-cache controls.", 422);
        var state = JsonSerializer.SerializeToElement(DecisionState(request.Input), Json);
        var mapped = new DecisionRequest { Model = request.Model, State = [new DecisionJsonPart(state)] };
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            DecisionQuestion target = question switch
            {
                OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion(),
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion { Criteria = choice.Choices.Select((option, j) =>
                    KeyValuePair.Create(OptionId(j), (DecisionInput?)Describe(option.Value.Value.ValueKind == JsonValueKind.String
                        ? option.Value.Value.GetString()! : option.Value.Value.GetRawText(), option.Description))).ToDictionary(StringComparer.Ordinal) },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion { Criteria = score.Levels.Select(level =>
                    (DecisionInput?)Describe(level.Label, level.Description)).ToArray() },
                _ => throw new ProviderRequestException("Unsupported NanoGPT decision question.")
            };
            target.Instructions = new DecisionInput(JsonSerializer.SerializeToElement(question.InstructionContent, Json));
            mapped.Questions.Add(QuestionId(i), target);
        }
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase), legacyMetadata: true);
        var result = await SendDecisionAsync(mapped, state, options, headers, ct);
        var raw = result.ProviderMetadata![Id];
        var (input, output) = Usage(raw);
        return new()
        {
            Model = RequiredModel(raw), Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = checked(input + output) },
            Answers = request.Questions.Select((question, i) => MapAnswer(question, result.Answers[QuestionId(i)],
                DecisionResults.Property(DecisionResults.Property(raw, "answers"), QuestionId(i)))).ToArray(),
            AdditionalProperties = new()
            {
                ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, Json),
                ["response"] = JsonSerializer.SerializeToElement(result.Response, Json)
            }
        };
    }

    private static JsonNode DecisionState(OpenAIDecisionInput input)
    {
        if (input.Text is { } text) return JsonValue.Create(text)!;
        var state = new JsonArray();
        foreach (var item in input.Items ?? [])
        {
            if (item is not OpenAIDecisionInputMessage { Phase: null } message)
                throw new ProviderRequestException("NanoGPT Decisions expects text or image messages, without tool history or message phases.", 422);
            if (message.Content.Text is { } plain) state.Add(plain);
            else foreach (var part in message.Content.Parts ?? [])
                switch (part)
                {
                    case OpenAIDecisionInputText { PromptCacheBreakpoint: null } value: state.Add(value.Text); break;
                    case OpenAIDecisionInputImage { PromptCacheBreakpoint: null } image:
                        var url = new JsonObject { ["url"] = image.ImageUrl };
                        if (image.Detail is not null) url["detail"] = image.Detail;
                        state.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = url });
                        break;
                    default: throw new ProviderRequestException($"Unsupported NanoGPT Decisions input part '{part.Type}'.", 422);
                }
        }
        return state;
    }

    private static DecisionAnswer ReadDecisionAnswer(DecisionQuestion question, JsonElement answer)
    {
        var type = DecisionResults.String(answer, "type");
        if (type == "refusal") return new DecisionRefusalAnswer();
        if (type != QuestionType(question)) throw new JsonException("NanoGPT answer type does not match its question.");
        if (answer.TryGetProperty("confidence", out var confidence)) _ = Probability(confidence);
        var probabilities = DecisionResults.Property(answer, "probabilities");
        switch (question)
        {
            case DecisionBooleanQuestion:
                return new DecisionBooleanAnswer { Probability = Probability(DecisionResults.Property(answer, "noul")) };
            case DecisionChoiceQuestion choice:
                var selected = DecisionResults.String(answer, "choice");
                var choices = ReadDistribution(probabilities, choice.Criteria.Keys);
                if (selected is null || !choices.TryGetValue(selected, out var p) || p + 1e-6 < choices.Values.Max())
                    throw new JsonException("NanoGPT returned an invalid choice.");
                return new DecisionChoiceAnswer { Choice = selected, Probabilities = choices };
            case DecisionScoreQuestion score:
                var keys = Enumerable.Range(0, score.Criteria.Count).Select(DecisionRequests.Index).ToArray();
                var levels = ReadDistribution(probabilities, keys);
                var value = DecisionResults.Number(DecisionResults.Property(answer, "score"));
                if (value < 0 || value > keys.Length - 1 || Math.Abs(value - keys.Select((key, i) => levels[key] * i).Sum()) > 1e-6)
                    throw new JsonException("NanoGPT returned an invalid probability-weighted score.");
                return new DecisionScoreAnswer { Score = value, Probabilities = levels };
            default: throw new JsonException("Unsupported NanoGPT decision answer.");
        }
    }

    private static OpenAIDecisionAnswer MapAnswer(OpenAIDecisionQuestion question, DecisionAnswer result, JsonElement native)
    {
        var mapped = (question, result) switch
        {
            (_, DecisionRefusalAnswer) => (OpenAIDecisionAnswer)new OpenAIDecisionRefusalAnswer(),
            (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer answer) => new OpenAIDecisionPredicateAnswer { Probability = answer.Probability },
            (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer answer) => new OpenAIDecisionChoiceAnswer
            {
                Choice = choice.Choices[int.Parse(answer.Choice[7..], CultureInfo.InvariantCulture)].Value,
                Confidence = Probability(DecisionResults.Property(native, "confidence")),
                Probabilities = choice.Choices.Select((option, i) => new OpenAIDecisionChoiceProbability
                    { Value = option.Value, Probability = answer.Probabilities![OptionId(i)] }).ToArray()
            },
            (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer answer) => new OpenAIDecisionScoreAnswer
            {
                Score = answer.Score / (score.Levels.Count - 1), Confidence = Probability(DecisionResults.Property(native, "confidence")),
                Probabilities = score.Levels.Select((level, i) => new OpenAIDecisionScoreProbability
                    { Label = level.Label, Value = i / (double)(score.Levels.Count - 1), Probability = answer.Probabilities![DecisionRequests.Index(i)] }).ToArray()
            },
            _ => throw new JsonException("Unexpected NanoGPT decision answer.")
        };
        mapped.Name = question.Name;
        return mapped;
    }

    private static Dictionary<string, double> ReadDistribution(JsonElement body, IEnumerable<string> keys)
        => body.ValueKind == JsonValueKind.Object ? Distribution(body.EnumerateObject().Select(x => (x.Name, Probability(x.Value))), keys)
            : throw new JsonException("Missing NanoGPT decision probability map.");

    private static string QuestionType(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;
    private static string QuestionId(int index) => "question-" + DecisionRequests.Index(index);
    private static string OptionId(int index) => "option-" + DecisionRequests.Index(index);
    private static DecisionInput Describe(string label, string? description) => new(string.IsNullOrEmpty(description) ? label : $"{label}: {description}");
}
