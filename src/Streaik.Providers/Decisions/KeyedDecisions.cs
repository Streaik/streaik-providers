using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers.Decisions;

// System One and JEV both use state and a keyed set of noul/choice/score questions.
internal static class KeyedDecisions
{
    internal static async Task<DecisionResponse> SendAsync(HttpClient client, string provider, string key,
        DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct, bool jev = false, bool greenPT = false,
        bool decisionNode = false, bool telnyx = false)
    {
        var tarka = provider == TarkaProvider.Id;
        var structured = decisionNode || tarka;
        DecisionRequests.Validate(request, requiresInstructions: !structured);
        if (!decisionNode && request.Questions.Count > (tarka ? 128 : greenPT ? 32 : jev || telnyx ? 64 : 400)) throw new ProviderRequestException("Too many decision questions.");
        var model = telnyx ? TelnyxModel(request.Model) : request.Model;
        var scoredSystemOne = greenPT || telnyx;
        var state = DecisionRequests.State(request);
        if (state.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) throw new ProviderRequestException("Decision state cannot be null.");
        if (telnyx && ContainsDecisionMedia(state)) throw new ProviderRequestException("Telnyx Decisions supports text-only inputs.");
        if (structured && request.State is not [DecisionJsonPart]) state = SystemOneState(state, tarka);
        var questions = new Dictionary<string, object>();
        foreach (var (id, question) in request.Questions)
        {
            if ((jev || greenPT) && (id.Length > 128 || id == "__proto__")) throw new ProviderRequestException("Invalid decision question ID.");
            var instructions = question.Instructions?.Value;
            if (!jev && !scoredSystemOne && !structured && instructions?.ValueKind != JsonValueKind.String) throw new ProviderRequestException("Keln decision instructions must be text.");
            if (telnyx && instructions is { } instruction && ContainsDecisionMedia(instruction))
                throw new ProviderRequestException("Telnyx Decisions supports text-only instructions.");
            var item = new Dictionary<string, object?> { ["type"] = Type(question) };
            if (!structured || instructions is not null)
                item["instructions"] = scoredSystemOne || structured ? instructions : Render(question.Instructions);
            switch (question)
            {
                case DecisionBooleanQuestion { Criteria: { } criteria }:
                    if (telnyx)
                    {
                        var descriptions = new Dictionary<string, string>();
                        if (criteria.True is { } yes) descriptions["true"] = TextCriterion(yes);
                        if (criteria.False is { } no) descriptions["false"] = TextCriterion(no);
                        item["criteria"] = descriptions;
                    }
                    else item["criteria"] = jev ? new Dictionary<string, string?> { ["true"] = Render(criteria.True), ["false"] = Render(criteria.False) } : criteria;
                    break;
                case DecisionChoiceQuestion choice:
                    if (greenPT && choice.Criteria.Count > 255) throw new ProviderRequestException("GreenPT supports at most 255 choice keys.");
                    if ((jev || telnyx) && (choice.Criteria.Count > 64 || choice.Criteria.Keys.Any(string.IsNullOrWhiteSpace)))
                        throw new ProviderRequestException("This provider supports at most 64 nonempty choice keys.");
                    item["criteria"] = telnyx ? choice.Criteria.ToDictionary(x => x.Key, x => x.Value is { } value ? TextCriterion(value) : null)
                        : jev ? choice.Criteria.ToDictionary(x => x.Key, x => Render(x.Value)) : choice.Criteria;
                    break;
                case DecisionScoreQuestion score:
                    if (greenPT && score.Criteria.Count() > 10) throw new ProviderRequestException("GreenPT supports at most 10 score levels.");
                    if (jev && (score.Criteria.Count() > 64 || score.Criteria.Any(x => x is null)))
                        throw new ProviderRequestException("JEV supports at most 64 non-null score levels.");
                    if (telnyx && score.Criteria.Count() > 64) throw new ProviderRequestException("Telnyx supports at most 64 score levels.");
                    item["criteria"] = telnyx ? score.Criteria.Select(TextCriterion).ToArray() : jev ? score.Criteria.Select(Render).ToArray() : score.Criteria;
                    break;
            }
            questions.Add(id, item);
        }
        var payload = new Dictionary<string, object> { ["model"] = model, ["state"] = state, ["questions"] = questions };
        foreach (var option in DecisionRequests.Options(request, provider))
        {
            if (!(decisionNode && option.Name is "assets" or "images")
                && !(tarka && option.Name is "assets" or "user" or "trace" or "provider" or "session_id")
                && (!jev || option.Name is not ("provider" or "providers_blocked" or "provider_order" or "si_route" or "user")))
                throw new ProviderRequestException($"Unsupported decision option '{option.Name}'.");
            if (option.Name == "user" && option.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                throw new ProviderRequestException("JEV user must be a string or null.");
            payload[option.Name] = option.Value;
        }
        var wire = JsonSerializer.SerializeToElement(payload, DecisionRequests.Json);
        if (jev) ValidateSize(wire);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, tarka ? "decisions" : telnyx ? "ai/typesafe/v1/systemone" : decisionNode ? "v1/systemone" : greenPT ? "systemone" : "v1/decisions",
            wire, NativeHttp.Bearer(key), headers, DecisionRequests.Json, ct, decisionNode ? DecisionNodeError : null,
            decisionNode ? DecisionNodeErrorCode : null);
        body = NativeMediaOptions.SafeResult(body, key);
        if (scoredSystemOne && String(body, "model") != model) throw new JsonException("Decision response model mismatch.");
        var native = Property(body, "answers");
        if (native.ValueKind != JsonValueKind.Object || native.EnumerateObject().Count() != questions.Count
            || telnyx && native.EnumerateObject().Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != questions.Count)
            throw new JsonException("The decision response must answer each question exactly once.");
        var answers = request.Questions.ToDictionary(x => x.Key, x => ReadAnswer(x.Value, Property(native, x.Key), jev, scoredSystemOne, structured, telnyx), StringComparer.Ordinal);
        var usage = Property(body, "usage");
        var output = jev && Property(usage, "output_tokens").ValueKind == JsonValueKind.Undefined ? 0 : Integer(usage, "output_tokens");
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        if (telnyx)
            foreach (var header in responseHeaders.Where(field => field.Value?.Contains(key, StringComparison.Ordinal) == true).ToArray())
                responseHeaders.Remove(header.Key);
        if (decisionNode)
            foreach (var (name, value) in upstream)
                if (name.ToLowerInvariant() is "x-decisionnode-request-id" or "x-decisionnode-model" or "x-decisionnode-latency-ms"
                    or "x-decisionnode-image-tokens" or "x-decisionnode-safety" or "server-timing") responseHeaders[name] = value;
        return Sdk(provider, jev ? String(body, "model") ?? request.Model : RequiredModel(body), body,
            responseHeaders, answers, Integer(usage, "input_tokens"), output);
    }

    internal static string? DecisionNodeError(JsonElement body)
    {
        var detail = Property(body, "detail");
        var message = ProviderErrorText.FromJson(body);
        if (message is null && detail.ValueKind == JsonValueKind.Array)
            message = string.Join("; ", detail.EnumerateArray().Select(issue => String(issue, "msg") ?? String(issue, "type")).OfType<string>());
        return message;
    }

    internal static string? DecisionNodeErrorCode(JsonElement body) => ProviderErrorText.ReadString(Property(Property(body, "detail"), "error_type"));

    internal static void ValidateSize(JsonElement wire)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(wire.GetRawText()) > 10 * 1024 * 1024)
            throw new ProviderRequestException("SurplusIntelligence decisions are limited to 10 MB.", 413);
    }

    private static DecisionAnswer ReadAnswer(DecisionQuestion question, JsonElement body, bool jev, bool greenPT, bool decisionNode, bool telnyx)
    {
        var type = String(body, "type");
        if (jev && type == "refusal") return new DecisionRefusalAnswer();
        if (type != Type(question)) throw new JsonException("Decision answer type does not match its question.");
        var probabilities = Property(body, "probabilities");
        switch (question)
        {
            case DecisionBooleanQuestion:
                return new DecisionBooleanAnswer { Probability = Probability(Property(body, "noul")) };
            case DecisionChoiceQuestion choice:
                var key = String(body, "choice");
                if (greenPT || decisionNode) _ = Probability(Property(body, "confidence"));
                var choices = ReadDistribution(probabilities, choice.Criteria.Keys, jev || greenPT || decisionNode);
                if (key is null || !choice.Criteria.ContainsKey(key) || !decisionNode && choices is not null && choices[key] + 1e-6 < choices.Values.Max())
                    throw new JsonException("Invalid decision choice.");
                return new DecisionChoiceAnswer { Choice = key, Probabilities = choices };
            case DecisionScoreQuestion score:
                var keys = Enumerable.Range(0, score.Criteria.Count()).Select(DecisionRequests.Index).ToArray();
                if (greenPT || decisionNode)
                {
                    _ = Probability(Property(body, "confidence"));
                    var legend = Property(body, "legend");
                    if (legend.ValueKind != JsonValueKind.Object || legend.EnumerateObject().Count() != keys.Length
                        || keys.Any(key => !legend.TryGetProperty(key, out var label) || telnyx && label.ValueKind != JsonValueKind.String))
                        throw new JsonException("Invalid System One decision score legend.");
                }
                var levels = ReadDistribution(probabilities, keys, jev || greenPT || decisionNode);
                var value = Number(Property(body, "score"));
                // DecisionNode's reported expected score is computed before rounding the distribution.
                if (value < 0 || value > keys.Length - 1 || !decisionNode && levels is not null
                    && Math.Abs(value - keys.Select((k, i) => levels[k] * i).Sum()) > (jev ? 0.001 : 1e-6))
                    throw new JsonException("Invalid probability-weighted decision score.");
                return new DecisionScoreAnswer { Score = value, Probabilities = levels };
            default: throw new JsonException("Unsupported decision answer.");
        }
    }

    private static Dictionary<string, double>? ReadDistribution(JsonElement body, IEnumerable<string> keys, bool required)
        => body.ValueKind == JsonValueKind.Undefined && !required ? null : body.ValueKind == JsonValueKind.Object
            ? Distribution(body.EnumerateObject().Select(x => (x.Name, Probability(x.Value))), keys)
            : throw new JsonException("Expected a decision probability map.");

    private static string Type(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;
    private static string? Render(DecisionInput? input) => input is null ? null : input.Value.ValueKind == JsonValueKind.String
        ? input.Value.GetString() : input.Value.GetRawText();

    private static string TelnyxModel(string model) => model.ToLowerInvariant() switch
    {
        "decision-flash" or "telnyx/decision-flash" => "telnyx/decision-flash",
        "decision-pro" or "telnyx/decision-pro" => "telnyx/decision-pro",
        _ => throw new ProviderRequestException("Unsupported Telnyx decision model.", 422)
    };

    private static string TextCriterion(DecisionInput? input) => input?.Value.ValueKind == JsonValueKind.String
        ? input.Value.GetString()! : throw new ProviderRequestException("Telnyx decision criteria must be text.");

    private static bool ContainsDecisionMedia(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.EnumerateArray().Any(ContainsDecisionMedia),
        JsonValueKind.Object => String(value, "type") is "input_image" or "input_audio" or "image" or "image_url" or "audio"
            || value.EnumerateObject().Any(field => ContainsDecisionMedia(field.Value)),
        _ => false
    };

    internal static async Task<OpenAIDecisionResponse> SendSystemOneAsync(HttpClient client, string provider, string key,
        OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct, bool greenPT = false, bool decisionNode = false,
        bool telnyx = false)
    {
        DecisionRequests.Validate(request);
        var tarka = provider == TarkaProvider.Id;
        var structured = decisionNode || tarka;
        if (request.SafetyIdentifier is not null || !structured && request.AdditionalProperties?.Count > 0
            || request.PromptCacheKey is not null || request.PromptCacheOptions is not null)
            throw new ProviderRequestException("System One does not support additional OpenAI decision options.");
        var scoredSystemOne = greenPT || telnyx;
        if (telnyx && request.Questions.Count > 64) throw new ProviderRequestException("Too many Telnyx decision questions.");
        var state = scoredSystemOne && request.Input.Text is null ? JsonSerializer.SerializeToElement(new { messages = request.Input }, DecisionRequests.Json)
            : JsonSerializer.SerializeToElement(request.Input, DecisionRequests.Json);
        var mapped = new DecisionRequest { Model = request.Model, State = [new DecisionJsonPart(structured ? SystemOneState(state, tarka) : state)] };
        if (structured && request.AdditionalProperties is { Count: > 0 } options)
            mapped.ProviderOptions = new() { [provider] = JsonSerializer.SerializeToElement(options, DecisionRequests.Json) };
        string QuestionId(int i) => (scoredSystemOne ? "question-" : "") + DecisionRequests.Index(i);
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            var item = question switch
            {
                OpenAIDecisionPredicateQuestion => (DecisionQuestion)new DecisionBooleanQuestion(),
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion { Criteria = choice.Choices.Select((option, j) =>
                    KeyValuePair.Create((scoredSystemOne ? "option-" : "") + DecisionRequests.Index(j), Describe(option.Value.Value.ToString(), option.Description))).ToDictionary() },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion { Criteria = score.Levels.Select(level => Describe(level.Label, level.Description)).ToArray() },
                _ => throw new ProviderRequestException("Unsupported decision question.")
            };
            if (scoredSystemOne || structured)
            {
                var instructions = JsonSerializer.SerializeToElement(question.InstructionContent, DecisionRequests.Json);
                item.Instructions = new DecisionInput(structured ? SystemOneState(instructions, tarka) : instructions);
            }
            else item.Instructions = new DecisionInput(question.InstructionContent.Text
                ?? throw new ProviderRequestException("Keln decision instructions must be text."));
            mapped.Questions.Add(QuestionId(i), item);
        }
        var result = await SendAsync(client, provider, key, mapped, headers, ct, greenPT: greenPT, decisionNode: decisionNode, telnyx: telnyx);
        var body = (JsonElement)result.Response!.Body!;
        var usage = Property(body, "usage").Deserialize<OpenAIDecisionUsage>(DecisionRequests.Json)!;
        usage.TotalTokens = checked(usage.InputTokens + usage.OutputTokens);
        return new()
        {
            Model = RequiredModel(body), Usage = usage,
            Answers = request.Questions.Select((question, i) => OpenAIAnswer(question, result.Answers[QuestionId(i)],
                scoredSystemOne || structured ? Property(Property(body, "answers"), QuestionId(i)) : default, scoredSystemOne)).ToArray(),
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata) }
        };
    }

    private static JsonElement SystemOneState(JsonElement state, bool tarka)
    {
        if (state.ValueKind != JsonValueKind.Array) return state;
        // A single user message is the native flat sequence. Keep structured history for multi-item input.
        if (state.GetArrayLength() == 1 && String(state[0], "role") == "user" && Property(state[0], "content") is
            { ValueKind: JsonValueKind.Array } parts) state = parts;
        return JsonSerializer.SerializeToElement(Translate(state), DecisionRequests.Json);

        JsonNode? Translate(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Array => new JsonArray(value.EnumerateArray().Select(Translate).ToArray()),
            JsonValueKind.Object when tarka && String(value, "type") == "input_text" => JsonValue.Create(String(value, "text")),
            JsonValueKind.Object when tarka && String(value, "type") == "input_image" => new JsonObject
                { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = String(value, "image_url") } },
            JsonValueKind.Object when String(value, "type") == "input_text" => new JsonObject { ["type"] = "text", ["text"] = String(value, "text") },
            JsonValueKind.Object when String(value, "type") == "input_image" => new JsonObject { ["type"] = "image_url", ["image_url"] = String(value, "image_url") },
            JsonValueKind.Object => new JsonObject(value.EnumerateObject().Select(field => KeyValuePair.Create(field.Name, Translate(field.Value)))),
            _ => JsonNode.Parse(value.GetRawText())
        };
    }

    private static DecisionInput? Describe(string label, string? description) => new(description is null ? label : $"{label}: {description}");

    private static OpenAIDecisionAnswer OpenAIAnswer(OpenAIDecisionQuestion question, DecisionAnswer answer, JsonElement native, bool green)
    {
        var hasNativeConfidence = native.ValueKind == JsonValueKind.Object;
        var mapped = (question, answer) switch
        {
            (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer value) => (OpenAIDecisionAnswer)new OpenAIDecisionPredicateAnswer { Probability = value.Probability },
            (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer { Probabilities: { } probabilities } value) => new OpenAIDecisionChoiceAnswer
            {
                Choice = choice.Choices[int.Parse(green ? value.Choice[7..] : value.Choice, System.Globalization.CultureInfo.InvariantCulture)].Value,
                Confidence = hasNativeConfidence ? Probability(Property(native, "confidence")) : probabilities[value.Choice],
                Probabilities = choice.Choices.Select((option, i) => new OpenAIDecisionChoiceProbability
                    { Value = option.Value, Probability = probabilities[(green ? "option-" : "") + DecisionRequests.Index(i)] }).ToArray()
            },
            (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer { Probabilities: { } probabilities } value) => new OpenAIDecisionScoreAnswer
            {
                Score = green ? value.Score / (score.Levels.Count - 1d) : value.Score,
                Confidence = hasNativeConfidence ? Probability(Property(native, "confidence")) : probabilities.Values.Max(),
                Probabilities = score.Levels.Select((level, i) => new OpenAIDecisionScoreProbability
                    { Label = level.Label, Value = green ? i / (score.Levels.Count - 1d) : i, Probability = probabilities[DecisionRequests.Index(i)] }).ToArray()
            },
            _ => throw new JsonException("The OpenAI decision contract requires choice and score probability distributions.")
        };
        mapped.Name = question.Name;
        return mapped;
    }
}
