using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class VeniceProvider : IDecisionsProvider
{
    private static readonly HashSet<string> DecisionFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "state", "input", "questions", "stream", "safety_identifier", "prompt_cache_key", "prompt_cache_options" };

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        var fields = ReadScoped(Id, request.ProviderOptions, DecisionFields);
        var images = new List<JsonElement>();
        var state = request.State!.Value;
        if (state.ValueKind == JsonValueKind.Array && MediaHttp.Array(state).All(item => DecisionResults.String(item, "role") == "user"))
        {
            var input = state.Deserialize<OpenAIDecisionInput>(DecisionRequests.Json);
            if (input is not null) state = DecisionState(input, images);
        }
        return await SendDecisionAsync(request.Model, state, request.Questions, fields, images, headers, ct);
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null)
            throw new ProviderRequestException("Venice decisions do not support safety identifiers or prompt caching.");
        var options = Read(Id, request.AdditionalProperties, DecisionFields, legacyMetadata: true);
        var images = new List<JsonElement>();
        var state = DecisionState(request.Input, images);
        var questions = request.Questions.Select((question, i) => KeyValuePair.Create(DecisionRequests.Index(i), ToQuestion(question))).ToDictionary();
        var result = await SendDecisionAsync(request.Model, state, questions, options, images, headers, ct);
        var raw = result.ProviderMetadata![Id];
        var native = DecisionResults.Property(raw, "answers");
        var (input, output) = DecisionResults.Usage(raw);
        return new() { Model = DecisionResults.RequiredModel(raw), Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = checked(input + output) },
            Answers = request.Questions.Select((question, i) => ToOpenAIAnswer(question, result.Answers[DecisionRequests.Index(i)],
                DecisionResults.Property(native, DecisionRequests.Index(i)))).ToArray(),
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, DecisionRequests.Json) } };
    }

    private async Task<DecisionResponse> SendDecisionAsync(string model, JsonElement state, IReadOnlyDictionary<string, DecisionQuestion> questions,
        Dictionary<string, JsonElement> fields, List<JsonElement> images, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (state.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || state.ValueKind == JsonValueKind.Array && state.GetArrayLength() == 0)
            throw new ProviderRequestException("Venice requires nonempty decision state.");
        if (fields.Remove("images", out var supplied))
        {
            if (supplied.ValueKind != JsonValueKind.Array || supplied.GetArrayLength() == 0) throw new ProviderRequestException("Venice decision images must be a nonempty array.");
            images.AddRange(supplied.EnumerateArray());
        }
        if (images.Count > 4) throw new ProviderRequestException("Venice decisions support at most four images.");
        foreach (var image in images) ValidateImage(image);
        if (images.Count > 0) Set(fields, "images", images);
        Set(fields, "model", model);
        fields["state"] = state;
        Set(fields, "questions", questions.ToDictionary(pair => pair.Key, pair => QuestionBody(pair.Value), StringComparer.Ordinal));

        var key = ApiKey();
        using var client = CreateClient();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, "decisions", fields, Bearer(key), headers, DecisionRequests.Json, ct);
        raw = SafeResult(raw, key);
        var answers = DecisionResults.Property(raw, "answers");
        if (answers.ValueKind != JsonValueKind.Object || answers.EnumerateObject().Select(pair => pair.Name).Distinct(StringComparer.Ordinal).Count() != questions.Count
            || answers.EnumerateObject().Count() != questions.Count) throw new JsonException("Venice requires exactly one answer per question.");
        var (input, output) = DecisionResults.Usage(raw);
        return DecisionResults.Sdk(Id, DecisionResults.RequiredModel(raw), raw, NativeHttp.SafeResponseMetadataHeaders(responseHeaders),
            questions.ToDictionary(pair => pair.Key, pair => ReadDecisionAnswer(pair.Value, DecisionResults.Property(answers, pair.Key)), StringComparer.Ordinal), input, output);
    }

    private static object QuestionBody(DecisionQuestion question)
    {
        var fields = new Dictionary<string, object?> { ["type"] = DecisionType(question), ["instructions"] = question.Instructions!.Value };
        switch (question)
        {
            case DecisionBooleanQuestion { Criteria: { } criteria }:
                fields["criteria"] = new Dictionary<string, string?> { ["true"] = Criterion(criteria.True), ["false"] = Criterion(criteria.False) }; break;
            case DecisionChoiceQuestion choice:
                fields["criteria"] = choice.Criteria.ToDictionary(pair => pair.Key, pair => Criterion(pair.Value, nullable: true)); break;
            case DecisionScoreQuestion score:
                fields["criteria"] = score.Criteria.Select(value => Criterion(value)).ToArray(); break;
        }
        return fields;
    }

    private static string DecisionType(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;
    private static string? Criterion(DecisionInput? input, bool nullable = false) => input?.Value.ValueKind == JsonValueKind.String
        ? input.Value.GetString() : nullable && (input is null || input.Value.ValueKind == JsonValueKind.Null) ? null
        : throw new ProviderRequestException("Venice decision criteria must be text; only choice descriptions may be null.");

    private static DecisionAnswer ReadDecisionAnswer(DecisionQuestion question, JsonElement raw)
    {
        if (DecisionResults.String(raw, "type") != DecisionType(question)) throw new JsonException("Venice decision answer type mismatch.");
        if (question is DecisionBooleanQuestion) return new DecisionBooleanAnswer { Probability = DecisionResults.Probability(DecisionResults.Property(raw, "noul")) };
        _ = DecisionResults.Probability(DecisionResults.Property(raw, "confidence"));
        var distribution = DecisionResults.Property(raw, "probabilities");
        if (distribution.ValueKind != JsonValueKind.Object) throw new JsonException("Missing Venice decision probability map.");
        var values = distribution.EnumerateObject().Select(pair => (pair.Name, DecisionResults.Probability(pair.Value)));
        if (question is DecisionChoiceQuestion choice)
        {
            var probabilities = DecisionResults.Distribution(values, choice.Criteria.Keys);
            var selected = DecisionResults.String(raw, "choice");
            if (selected is null || !probabilities.TryGetValue(selected, out var probability) || probability + 1e-6 < probabilities.Values.Max())
                throw new JsonException("Venice returned an invalid choice.");
            return new DecisionChoiceAnswer { Choice = selected, Probabilities = probabilities };
        }
        if (question is DecisionScoreQuestion score)
        {
            var keys = Enumerable.Range(0, score.Criteria.Count).Select(DecisionRequests.Index).ToArray();
            var probabilities = DecisionResults.Distribution(values, keys);
            var number = DecisionResults.Number(DecisionResults.Property(raw, "score"));
            var legend = DecisionResults.Property(raw, "legend");
            if (legend.ValueKind != JsonValueKind.Object || legend.EnumerateObject().Count() != keys.Length || keys.Where((key, i) =>
                DecisionResults.String(legend, key) != Criterion(score.Criteria[i])).Any() || number < 0 || number > keys.Length - 1
                || Math.Abs(number - keys.Select((key, i) => probabilities[key] * i).Sum()) > 1e-6)
                throw new JsonException("Invalid Venice probability-weighted decision score or legend.");
            return new DecisionScoreAnswer { Score = number, Probabilities = probabilities };
        }
        throw new JsonException("Unsupported Venice decision answer.");
    }

    private static DecisionQuestion ToQuestion(OpenAIDecisionQuestion question)
    {
        DecisionQuestion result = question switch
        {
            OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion(),
            OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion { Criteria = choice.Choices.Select((option, i) =>
                KeyValuePair.Create(DecisionRequests.Index(i), Describe(option.Value.Value.GetRawText(), option.Description))).ToDictionary() },
            OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion { Criteria = score.Levels.Select(level => Describe(level.Label, level.Description)).ToArray() },
            _ => throw new ProviderRequestException("Unsupported Venice decision question.")
        };
        result.Instructions = new DecisionInput(JsonSerializer.SerializeToElement(question.InstructionContent, DecisionRequests.Json));
        return result;

        static DecisionInput? Describe(string label, string? description) => new(description is null ? label : $"{label}: {description}");
    }

    private static OpenAIDecisionAnswer ToOpenAIAnswer(OpenAIDecisionQuestion question, DecisionAnswer value, JsonElement raw)
    {
        double Confidence() => DecisionResults.Probability(DecisionResults.Property(raw, "confidence"));
        OpenAIDecisionAnswer result = (question, value) switch
        {
            (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer answer) => new OpenAIDecisionPredicateAnswer { Probability = answer.Probability },
            (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer { Probabilities: { } probabilities } answer) => new OpenAIDecisionChoiceAnswer
            {
                Choice = choice.Choices[int.Parse(answer.Choice, CultureInfo.InvariantCulture)].Value, Confidence = Confidence(),
                Probabilities = choice.Choices.Select((option, i) => new OpenAIDecisionChoiceProbability
                    { Value = option.Value, Probability = probabilities[DecisionRequests.Index(i)] }).ToArray()
            },
            (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer { Probabilities: { } probabilities } answer) => new OpenAIDecisionScoreAnswer
            {
                Score = answer.Score / (score.Levels.Count - 1d), Confidence = Confidence(),
                Probabilities = score.Levels.Select((level, i) => new OpenAIDecisionScoreProbability
                    { Label = level.Label, Value = i / (score.Levels.Count - 1d), Probability = probabilities[DecisionRequests.Index(i)] }).ToArray()
            },
            _ => throw new JsonException("Invalid Venice decision answer.")
        };
        result.Name = question.Name;
        return result;
    }

    private static JsonElement DecisionState(OpenAIDecisionInput input, List<JsonElement> images)
    {
        if (input.Text is { } text) return JsonSerializer.SerializeToElement(text);
        var messages = new JsonArray();
        foreach (var item in input.Items ?? [])
        {
            if (item is not OpenAIDecisionInputMessage { Role: "user", Phase: null } message)
                throw new ProviderRequestException("Venice decisions support only user messages without phases.");
            if (message.Content.Text is not null) { messages.Add(JsonSerializer.SerializeToNode(message, DecisionRequests.Json)); continue; }
            var parts = new JsonArray();
            foreach (var part in message.Content.Parts ?? [])
                if (part is OpenAIDecisionInputImage { PromptCacheBreakpoint: null, Detail: null or "auto" } image)
                    images.Add(JsonSerializer.SerializeToElement(image.ImageUrl));
                else if (part is OpenAIDecisionInputText { PromptCacheBreakpoint: null } textPart) parts.Add(JsonSerializer.SerializeToNode(textPart, DecisionRequests.Json));
                else throw new ProviderRequestException("Venice decisions support only text and images without prompt caching or image detail overrides.");
            if (parts.Count > 0) messages.Add(new JsonObject { ["role"] = "user", ["content"] = parts });
        }
        return messages.Count == 0 ? JsonSerializer.SerializeToElement(new JsonObject()) : JsonSerializer.SerializeToElement(messages);
    }

    private static void ValidateImage(JsonElement image)
    {
        const int limit = 13_631_488;
        string? data = null;
        if (image.ValueKind == JsonValueKind.String && image.GetString() is { Length: <= limit } url && url.IndexOf(',') is > 0 and var comma
            && url[..comma] is "data:image/png;base64" or "data:image/jpeg;base64" or "data:image/jpg;base64") data = url[(comma + 1)..];
        else if (image.ValueKind == JsonValueKind.Object && image.EnumerateObject().Count() == 2
            && DecisionResults.String(image, "content_type") is "image/png" or "image/jpeg" or "image/jpg") data = DecisionResults.String(image, "base64");
        if (data is not { Length: > 0 and <= limit } || data.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or '/' or '=')))
            throw new ProviderRequestException("Venice decision images require inline PNG or JPEG base64 data.");
        try { _ = Convert.FromBase64String(data); }
        catch (FormatException) { throw new ProviderRequestException("Invalid Venice decision image base64."); }
    }
}
