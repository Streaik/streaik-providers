using System.Globalization;
using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ParallelAI;

internal sealed partial class ParallelProvider
{
    private static readonly HashSet<string> DecisionControls = new(StringComparer.OrdinalIgnoreCase) { "state", "questions", "model", "mode", "stream" };

    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Parallel supports the keyed Decisions contract, not the OpenAI Decisions contract.", 422);

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.Questions.Count > 100) throw new ProviderRequestException("Parallel supports at most 100 decision questions.");
        var state = DecisionRequests.State(request, allowImages: false);
        if (state.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) throw new ProviderRequestException("Parallel requires decision state.");
        var questions = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (id, question) in request.Questions)
        {
            if (id.Length == 0 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                throw new ProviderRequestException("Parallel question IDs must contain only ASCII letters, numbers, underscores, and hyphens.");
            questions[id] = DecisionQuestionPayload(question);
        }

        var options = DecisionRequests.Options(request, Id).ToDictionary(option => option.Name, option => option.Value, StringComparer.OrdinalIgnoreCase);
        if (options.TryGetValue("mode", out var mode) && (mode.ValueKind != JsonValueKind.String || !mode.ValueEquals("fast")))
            throw new ProviderRequestException("Parallel Decisions supports only 'fast' mode.");
        var payload = NativeMediaOptions.ReadFlat(Id, options, DecisionControls);
        if (payload.TryGetValue("advanced_settings", out var advanced) && advanced.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            throw new ProviderRequestException("Parallel advanced_settings must be an object.");
        payload["mode"] = Value("fast");
        payload["state"] = state;
        payload["questions"] = Value(questions);

        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "v1/decisions", payload,
            outgoing => outgoing.TryAddWithoutValidation("x-api-key", key), headers, Json, ct);
        var body = NativeMediaOptions.SafeResult(raw, key);
        var native = Property(body, "answers");
        var decisionId = String(body, "decision_id");
        if (native.ValueKind != JsonValueKind.Object || native.EnumerateObject().Count() != questions.Count
            || string.IsNullOrWhiteSpace(decisionId) || Property(body, "citations").ValueKind != JsonValueKind.Array)
            throw new JsonException("Parallel returned an invalid decision response.");
        var answers = request.Questions.ToDictionary(pair => pair.Key,
            pair => ReadDecisionAnswer(pair.Value, Property(native, pair.Key)), StringComparer.Ordinal);
        var (input, output) = DecisionResults.Usage(body);
        var result = DecisionResults.Sdk(Id, request.Model, body, NativeHttp.SafeResponseMetadataHeaders(upstream), answers, input, output);
        result.Response!.Id = decisionId;
        return result;
    }

    private static Dictionary<string, object?> DecisionQuestionPayload(DecisionQuestion question)
    {
        var fields = new Dictionary<string, object?>
        {
            ["type"] = question is DecisionBooleanQuestion ? "noul" : question.Type,
            ["instructions"] = Render(question.Instructions)
        };
        switch (question)
        {
            case DecisionBooleanQuestion { Criteria: { } criteria }:
                fields["criteria"] = new Dictionary<string, string?> { ["true"] = Render(criteria.True), ["false"] = Render(criteria.False) };
                break;
            case DecisionChoiceQuestion { Criteria.Count: >= 2 and <= 255 } choice:
                fields["criteria"] = choice.Criteria.ToDictionary(pair => pair.Key, pair => Render(pair.Value));
                break;
            case DecisionScoreQuestion { Criteria.Count: >= 2 and <= 10 } score when score.Criteria.All(level => level is not null):
                fields["criteria"] = score.Criteria.Select(Render).ToArray();
                break;
            case DecisionBooleanQuestion: break;
            default: throw new ProviderRequestException("Parallel supports 2–255 choices or 2–10 non-null score levels.");
        }
        return fields;
    }

    private static string? Render(DecisionInput? input) => input is null ? null : input.Value.ValueKind == JsonValueKind.String
        ? input.Value.GetString() : input.Value.GetRawText();

    private static DecisionAnswer ReadDecisionAnswer(DecisionQuestion question, JsonElement answer)
    {
        var type = String(answer, "type");
        if (type == "refusal") return new DecisionRefusalAnswer();
        return (question, type) switch
        {
            (DecisionBooleanQuestion, "noul") => new DecisionBooleanAnswer { Probability = DecisionResults.Probability(Property(answer, "noul")) },
            (DecisionChoiceQuestion choice, "choice") when String(answer, "choice") is { } selected && choice.Criteria.ContainsKey(selected)
                => new DecisionChoiceAnswer { Choice = selected, Probabilities = Distribution(answer, choice.Criteria.Keys) },
            (DecisionScoreQuestion score, "score") when DecisionResults.Number(Property(answer, "score")) is >= 0 and { } value && value <= score.Criteria.Count - 1
                => new DecisionScoreAnswer { Score = value, Probabilities = Distribution(answer,
                    Enumerable.Range(0, score.Criteria.Count).Select(index => index.ToString(CultureInfo.InvariantCulture))) },
            _ => throw new JsonException("Parallel decision answer does not match the question.")
        };
    }

    private static Dictionary<string, double>? Distribution(JsonElement answer, IEnumerable<string> keys)
        => Property(answer, "probabilities") switch
        {
            { ValueKind: JsonValueKind.Undefined } => null,
            { ValueKind: JsonValueKind.Object } map => DecisionResults.Distribution(
                map.EnumerateObject().Select(pair => (pair.Name, DecisionResults.Probability(pair.Value))), keys),
            _ => throw new JsonException("Invalid Parallel decision probabilities.")
        };
}
