using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class FastRouterProvider : IDecisionsProvider
{
    private static readonly HashSet<string> DecisionFields = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "state", "questions", "stream" };

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        var names = request.Questions.Select(question => question.Name).OfType<string>().ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length) throw new ProviderRequestException("FastRouter decision question names must be unique.");
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        foreach (var name in fields.Keys.Where(name => name.Equals("state", StringComparison.OrdinalIgnoreCase) || name.Equals("stream", StringComparison.OrdinalIgnoreCase)).ToArray())
            fields.Remove(name);
        Set(fields, "model", request.Model);
        Set(fields, "input", request.Input);
        var choices = new Dictionary<int, IReadOnlyList<OpenAIDecisionChoice>>();
        var wireNames = new HashSet<string>(names, StringComparer.Ordinal);
        var questions = request.Questions.Select((original, index) =>
        {
            var name = original.Name;
            if (name is null)
            {
                name = "question-" + DecisionRequests.Index(index);
                while (!wireNames.Add(name)) name += "-";
            }
            var question = JsonSerializer.SerializeToNode(original, Json)!.AsObject();
            question["name"] = name;
            if (original is OpenAIDecisionChoiceQuestion choice && choice.Choices.Any(option => option.Value.Value.ValueKind != JsonValueKind.String))
            {
                choices[index] = choice.Choices;
                question["choices"] = JsonSerializer.SerializeToNode(choice.Choices.Select((option, i) =>
                    new OpenAIDecisionChoice { Value = DecisionRequests.Index(i), Description = option.Description }), Json);
            }
            return question;
        }).ToArray();
        Set(fields, "questions", questions);
        var (body, _) = await SendDecisionsAsync(fields, headers, ct);
        var usage = Property(body, "usage");
        var input = Count(usage, "input_tokens", "total_input_tokens");
        var output = Count(usage, "output_tokens", "total_output_tokens");
        var answers = Property(body, "answers");
        var indexed = Array(answers).ToArray();
        if (answers.ValueKind == JsonValueKind.Array && indexed.Length != questions.Length)
            throw new JsonException("FastRouter returned a mismatched decision answer count.");
        var result = request.Questions.Select((question, index) =>
        {
            var name = questions[index]["name"]!.GetValue<string>();
            var raw = answers.ValueKind == JsonValueKind.Array ? indexed[index] : Property(answers, name);
            if (answers.ValueKind == JsonValueKind.Array && String(raw, "name") != name)
                throw new JsonException("FastRouter returned a mismatched decision answer name.");
            var mapped = ToOpenAiAnswer(raw, question, choices.GetValueOrDefault(index));
            mapped.Name = question.Name;
            return mapped;
        }).ToArray();
        return new() { Model = ServedModel(body), Answers = result, Usage = new() { InputTokens = input ?? 0, OutputTokens = output ?? 0,
            TotalTokens = Count(usage, "total_tokens") ?? (int)Math.Min(int.MaxValue, (long)(input ?? 0) + (output ?? 0)) },
            AdditionalProperties = new() { ["id"] = JsonSerializer.SerializeToElement(String(body, "id") ?? String(usage, "chat_id"), Json),
                ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(Id, body), Json) } };
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        var gemini = request.Model.StartsWith("google/gemini-decision-", StringComparison.Ordinal);
        var fields = ReadScoped(Id, request.ProviderOptions, DecisionFields);
        Set(fields, "model", request.Model);
        var state = DecisionRequests.State(request);
        fields[gemini ? "input" : "state"] = gemini ? GeminiInput(state, request.StateFormat == "sdk") : state;
        Set(fields, "questions", request.Questions.ToDictionary(entry => entry.Key, entry => NativeQuestion(entry.Value, gemini), StringComparer.Ordinal));
        var (body, upstreamHeaders) = await SendDecisionsAsync(fields, headers, ct);
        var native = Property(body, "answers");
        var indexed = Array(native).Where(value => String(value, "name") is not null)
            .ToDictionary(value => String(value, "name")!, StringComparer.Ordinal);
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
        foreach (var (id, question) in request.Questions)
        {
            var raw = native.ValueKind == JsonValueKind.Object ? Property(native, id) : indexed.GetValueOrDefault(id);
            answers[id] = IsRefusal(raw) ? new DecisionRefusalAnswer() : (question, String(raw, "type")) switch
            {
                (DecisionBooleanQuestion, "noul" or "predicate") => new DecisionBooleanAnswer { Probability = Probability(raw, "noul", "probability") },
                (DecisionChoiceQuestion, "choice") => new DecisionChoiceAnswer { Choice = String(raw, "choice") ?? throw new JsonException("Missing decision choice."),
                    Probabilities = DecisionDistribution(raw) },
                (DecisionScoreQuestion, "score") => new DecisionScoreAnswer { Score = Score(raw), Probabilities = DecisionDistribution(raw) },
                _ => throw new JsonException("FastRouter returned a mismatched decision answer type.")
            };
        }
        var usage = Property(body, "usage");
        return new()
        {
            Answers = answers, Usage = new() { InputTokens = Count(usage, "input_tokens", "total_input_tokens"), OutputTokens = Count(usage, "output_tokens", "total_output_tokens") },
            ProviderMetadata = Metadata(Id, body), Response = new() { Id = String(body, "id"), ModelId = ServedModel(body),
                Timestamp = DateTimeOffset.UtcNow, Headers = upstreamHeaders.ToDictionary(x => x.Key, x => (string?)x.Value), Body = body }
        };
    }

    private async Task<(JsonElement Body, Dictionary<string, string> Headers)> SendDecisionsAsync(Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var content = JsonContent.Create(fields, options: Json);
        var raw = await SendMediaAsync(HttpMethod.Post, "decisions", content, key, headers, ct);
        if (Property(raw.Body, "answers").ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            throw new JsonException("FastRouter returned no decision answer collection.");
        return (SafeResult(raw.Body, key), raw.Headers);
    }

    private static Dictionary<string, object?> NativeQuestion(DecisionQuestion question, bool gemini)
    {
        var fields = new Dictionary<string, object?> { ["type"] = question is DecisionBooleanQuestion ? "noul" : question.Type,
            ["instructions"] = question.Instructions!.Value };
        switch (question)
        {
            case DecisionBooleanQuestion { Criteria: { } criteria }:
                var descriptions = new Dictionary<string, string>();
                if (criteria.True is not null) descriptions[gemini ? "true_description" : "true"] = Guidance(criteria.True);
                if (criteria.False is not null) descriptions[gemini ? "false_description" : "false"] = Guidance(criteria.False);
                fields["criteria"] = descriptions;
                break;
            case DecisionChoiceQuestion choice:
                fields["criteria"] = choice.Criteria.ToDictionary(entry => entry.Key, entry => Guidance(entry.Value));
                break;
            case DecisionScoreQuestion score:
                fields["criteria"] = score.Criteria.Select(Guidance).ToArray();
                break;
        }
        return fields;
    }

    private static JsonElement GeminiInput(JsonElement state, bool sdk)
    {
        if (sdk)
        {
            var parts = Array(Property(Array(state).First(), "content"));
            return JsonSerializer.SerializeToElement(parts.Select(part =>
            {
                if (String(part, "type") == "input_text") return new Dictionary<string, string?> { ["type"] = "text", ["text"] = String(part, "text") };
                var url = String(part, "image_url") ?? throw new ProviderRequestException("Invalid Gemini decision image.");
                return new Dictionary<string, string?> { ["type"] = "image", ["mime_type"] = url[5..url.IndexOf(';')], ["data"] = url[(url.IndexOf(',') + 1)..] };
            }).ToArray(), Json);
        }
        if (state.ValueKind == JsonValueKind.String || IsBlock(state) || state.ValueKind == JsonValueKind.Array && Array(state).Any() && Array(state).All(IsBlock)) return state;
        return JsonSerializer.SerializeToElement(state.GetRawText(), Json);

        static bool IsBlock(JsonElement value) => String(value, "type") is "text" or "image" or "audio" or "video" or "document";
    }

    private static OpenAIDecisionAnswer ToOpenAiAnswer(JsonElement raw, OpenAIDecisionQuestion question, IReadOnlyList<OpenAIDecisionChoice>? mapped)
    {
        if (IsRefusal(raw)) return new OpenAIDecisionRefusalAnswer();
        var type = String(raw, "type");
        var distribution = DecisionDistribution(raw);
        return (question, type) switch
        {
            (OpenAIDecisionPredicateQuestion, "predicate" or "noul") => new OpenAIDecisionPredicateAnswer { Probability = Probability(raw, "probability", "noul") },
            (OpenAIDecisionChoiceQuestion, "choice") => new OpenAIDecisionChoiceAnswer { Choice = Original(String(raw, "choice") ?? throw new JsonException("Missing decision choice.")),
                Confidence = Confidence(raw), Probabilities = distribution?.Select(entry => new OpenAIDecisionChoiceProbability
                    { Value = Original(entry.Key), Probability = entry.Value }).ToArray() ?? [] },
            (OpenAIDecisionScoreQuestion score, "score") => new OpenAIDecisionScoreAnswer { Score = Score(raw), Confidence = Confidence(raw),
                Probabilities = score.Levels.Select((level, index) => (level, index)).Where(entry => distribution?.ContainsKey(DecisionRequests.Index(entry.index)) == true)
                    .Select(entry => new OpenAIDecisionScoreProbability { Label = entry.level.Label, Value = entry.index,
                        Probability = distribution![DecisionRequests.Index(entry.index)] }).ToArray() },
            _ => throw new JsonException("FastRouter returned a mismatched decision answer type.")
        };

        OpenAIDecisionChoiceValue Original(string value) => mapped is null ? value : int.TryParse(value, out var i) && i >= 0 && i < mapped.Count
            ? mapped[i].Value : throw new JsonException("FastRouter returned an unknown decision option.");
    }

    private static Dictionary<string, double>? DecisionDistribution(JsonElement item) => Property(item, "probabilities") switch
    {
        { ValueKind: JsonValueKind.Array } array => array.EnumerateArray().ToDictionary(value => Scalar(value, "value")
            ?? throw new JsonException("Invalid decision probability value."), value => Probability(value, "probability"), StringComparer.Ordinal),
        { ValueKind: JsonValueKind.Object } map => map.EnumerateObject().ToDictionary(value => value.Name, value => ProbabilityValue(value.Value), StringComparer.Ordinal),
        _ => null
    };

    private static bool IsRefusal(JsonElement value) => value.ValueKind == JsonValueKind.Undefined || String(value, "type") is "refusal" or "";
    private static double Score(JsonElement value) => Property(value, "score") is { ValueKind: JsonValueKind.Number } score
        && score.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0 ? number : throw new JsonException("Invalid FastRouter decision score.");
    private static double Confidence(JsonElement value) => Property(value, "confidence").ValueKind == JsonValueKind.Undefined ? 0 : Probability(value, "confidence");
    private static double Probability(JsonElement value, string first, string? second = null) => ProbabilityValue(
        Property(value, first) is { ValueKind: JsonValueKind.Undefined } && second is not null ? Property(value, second) : Property(value, first));
    private static double ProbabilityValue(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && number is >= 0 and <= 1
        ? number : throw new JsonException("Invalid FastRouter decision probability.");
    private static int? Count(JsonElement value, string first, string? second = null)
    {
        return Read(first) ?? (second is null ? null : Read(second));
        int? Read(string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } number
            && number.TryGetInt32(out var count) && count >= 0 ? count : null;
    }
    private static string ServedModel(JsonElement body) => String(body, "model") ?? throw new JsonException("FastRouter returned no decision model ID.");
    private static string Guidance(DecisionInput? input) => input?.Value.ValueKind == JsonValueKind.String ? input.Value.GetString()! : input?.Value.GetRawText() ?? "";

    internal static decimal? ReportedCost(JsonElement body) => Property(Property(body, "usage"), "cost") is { ValueKind: JsonValueKind.Number } value
        && value.TryGetDecimal(out var cost) && cost >= 0 ? cost : null;
    internal static int? DecisionInputTokens(JsonElement body) => Count(Property(body, "usage"), "input_tokens", "total_input_tokens");
    internal static object? DecisionTelemetry(JsonElement body)
    {
        var usage = Property(body, "usage");
        var input = Count(usage, "input_tokens", "total_input_tokens");
        var output = Count(usage, "output_tokens", "total_output_tokens");
        var total = Count(usage, "total_tokens");
        return input is not null || output is not null || total is not null ? new { input_tokens = input, output_tokens = output, total_tokens = total } : null;
    }
}
