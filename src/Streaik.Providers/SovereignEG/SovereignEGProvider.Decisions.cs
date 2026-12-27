using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers.SovereignEG;

internal sealed partial class SovereignEGProvider : IDecisionsProvider
{
    private static readonly HashSet<string> DecisionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "state", "questions", "safety_identifier", "prompt_cache_key", "prompt_cache_options", "stream" };

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideAsync(client, CompatiblePath("decisions"), key, request, headers, ct,
            validate: PrepareDecisions, normalize: body => NativeMediaOptions.SafeResult(body, key));
    }

    // SovereignEG can report null confidence and probabilities. Keep those on the wire without widening the OpenAI DTOs.
    internal async Task<JsonElement> DecideNativeAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideNativeAsync(client, CompatiblePath("decisions"), key, request, headers, ct,
            validate: PrepareDecisions, normalize: body => NativeMediaOptions.SafeResult(body, key), allowNullDistributions: true);
    }

    private static void PrepareDecisions(OpenAIDecisionRequest request, JsonElement? _)
        => request.AdditionalProperties = NativeMediaOptions.ReadFlat(Id, request.AdditionalProperties, DecisionControls);

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        var state = SystemOneState(request);
        var questions = request.Questions.ToDictionary(pair => pair.Key, pair => SystemOneQuestion(pair.Value), StringComparer.Ordinal);
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, DecisionControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        payload["state"] = state;
        NativeMediaOptions.Set(payload, "questions", questions);

        var key = ApiKey();
        using var client = CreateClient();
        var (body, upstreamHeaders) = await NativeHttp.PostJsonAsync(client, CompatiblePath("systemone"), payload, Bearer(key), headers, DecisionRequests.Json, ct);
        var native = Property(body, "answers");
        if (native.ValueKind != JsonValueKind.Object || !native.EnumerateObject().Select(answer => answer.Name)
            .Order(StringComparer.Ordinal).SequenceEqual(questions.Keys.Order(StringComparer.Ordinal)))
            throw new JsonException("SovereignEG System One must answer each question exactly once.");

        var answers = request.Questions.ToDictionary(pair => pair.Key,
            pair => SystemOneAnswer(pair.Value, native.GetProperty(pair.Key)), StringComparer.Ordinal);
        var (input, output) = Usage(body);
        return Sdk(Id, RequiredModel(body), NativeMediaOptions.SafeResult(body, key),
            NativeHttp.SafeResponseMetadataHeaders(upstreamHeaders), answers, input, output);
    }

    private static JsonElement SystemOneState(DecisionRequest request)
    {
        if (request.State is [DecisionJsonPart json]) return json.Value;
        var state = JsonSerializer.SerializeToElement(DecisionRequests.Messages(request.State), DecisionRequests.Json);
        var parts = new JsonArray();
        foreach (var part in state[0].GetProperty("content").EnumerateArray())
            parts.Add(String(part, "type") == "input_image"
                ? new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = String(part, "image_url") } }
                : JsonValue.Create(String(part, "text")));
        return JsonSerializer.SerializeToElement(parts, DecisionRequests.Json);
    }

    private static string SystemOneType(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;

    private static Dictionary<string, object> SystemOneQuestion(DecisionQuestion question)
    {
        var wire = new Dictionary<string, object> { ["type"] = SystemOneType(question), ["instructions"] = question.Instructions!.Value };
        switch (question)
        {
            case DecisionBooleanQuestion { Criteria: { } criteria }: wire["criteria"] = criteria; break;
            case DecisionChoiceQuestion choice: wire["criteria"] = choice.Criteria; break;
            case DecisionScoreQuestion score: wire["criteria"] = score.Criteria; break;
        }
        return wire;
    }

    private static DecisionAnswer SystemOneAnswer(DecisionQuestion question, JsonElement answer)
    {
        var type = String(answer, "type");
        if (type == "refusal") return new DecisionRefusalAnswer();
        if (type != SystemOneType(question)) throw new JsonException("SovereignEG answer type does not match the question.");
        var probabilities = Property(answer, "probabilities");
        return question switch
        {
            DecisionBooleanQuestion => new DecisionBooleanAnswer { Probability = Probability(Property(answer, "noul")) },
            DecisionChoiceQuestion choice when String(answer, "choice") is { } selected && choice.Criteria.ContainsKey(selected)
                => new DecisionChoiceAnswer { Choice = selected, Probabilities = ReadProbabilities(probabilities, choice.Criteria.Keys) },
            DecisionScoreQuestion score => new DecisionScoreAnswer { Score = Number(Property(answer, "score")),
                Probabilities = ReadProbabilities(probabilities, Enumerable.Range(0, score.Criteria.Count).Select(DecisionRequests.Index)) },
            _ => throw new JsonException("Invalid SovereignEG decision answer.")
        };
    }

    private static Dictionary<string, double>? ReadProbabilities(JsonElement value, IEnumerable<string> keys)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a SovereignEG probability map.");
        var expected = keys.ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var entry in value.EnumerateObject())
            if (!expected.Remove(entry.Name) || !result.TryAdd(entry.Name, Probability(entry.Value)))
                throw new JsonException("Unexpected SovereignEG probability key.");
        if (expected.Count != 0) throw new JsonException("Incomplete SovereignEG probability map.");
        return result;
    }
}
