using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SubQProvider
{
    private const int MaxQuestions = 128;
    private const int MaxImageBytes = 4 * 1024 * 1024;
    private const int MaxTotalImageBytes = 8 * 1024 * 1024;

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendDecisionAsync(request, headers, ct);

    private async Task<DecisionResponse> SendDecisionAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct,
        OpenAIDecisionInput? nativeInput = null)
    {
        DecisionRequests.Validate(request);
        var model = NativeModel(request.Model);
        if (!IsDecisionModel(model)) throw new ProviderRequestException("Use a SubQ Snap model for Decisions.", 422);
        if (request.Questions.Count > MaxQuestions)
            throw new ProviderRequestException($"SubQ supports at most {MaxQuestions} decision questions.");
        if (request.ProviderOptions?.TryGetValue(Id, out var options) == true && options.ValueKind != JsonValueKind.Null
            && DecisionRequests.Options(request, Id).Any())
            throw new ProviderRequestException("SubQ Decisions does not support provider options.", 422);

        var questions = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (id, question) in request.Questions)
        {
            if (id.Length > 100) throw new ProviderRequestException("SubQ decision question IDs cannot exceed 100 characters.");
            object? criteria = question switch
            {
                DecisionBooleanQuestion boolean => boolean.Criteria,
                DecisionChoiceQuestion { Criteria.Count: >= 2 and <= 255 } choice => choice.Criteria,
                DecisionScoreQuestion { Criteria.Count: >= 2 and <= 10 } score when score.Criteria.All(level => level is not null) => score.Criteria,
                _ => throw new ProviderRequestException("SubQ accepts 2–255 choice options or 2–10 non-null score levels per question.")
            };
            var wire = new Dictionary<string, object?> { ["type"] = NativeType(question), ["instructions"] = question.Instructions };
            if (criteria is not null) wire["criteria"] = criteria;
            questions[id] = wire;
        }

        var (state, images) = nativeInput is not null ? MapState(JsonSerializer.SerializeToElement(nativeInput, Json))
            : request.State is [DecisionJsonPart json] ? (json.Value, new List<string>()) : MapState(DecisionRequests.State(request));
        var payload = new Dictionary<string, object> { ["model"] = model, ["state"] = state, ["questions"] = questions };
        if (images.Count > 0) payload["images"] = MapImages(images);

        var key = ApiKey();
        using var client = CreateClient();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, "systemone", payload, NativeHttp.Bearer(key), headers, Json, ct);
        var body = NativeMediaOptions.SafeResult(raw, key);
        var rawAnswers = Property(raw, "answers");
        if (rawAnswers.ValueKind != JsonValueKind.Object) throw new JsonException("Missing SubQ decision answers.");

        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
        foreach (var (id, question) in request.Questions)
        {
            var answer = Property(rawAnswers, id);
            if (String(answer, "type") != NativeType(question)) throw new JsonException("Unexpected SubQ decision answer type.");
            answers[id] = question switch
            {
                DecisionBooleanQuestion => new DecisionBooleanAnswer { Probability = Probability(Property(answer, "noul")) },
                DecisionChoiceQuestion choice => ReadChoice(answer, choice),
                DecisionScoreQuestion score => ReadScore(answer, score),
                _ => throw new JsonException("Unexpected SubQ decision question type.")
            };
        }

        var safeHeaders = NativeHttp.SafeResponseMetadataHeaders(responseHeaders);
        foreach (var name in safeHeaders.Keys.ToArray())
            safeHeaders[name] = ProviderErrorText.Sanitize(safeHeaders[name], [key]);
        var usage = Property(raw, "usage");
        return new()
        {
            Answers = answers, Warnings = [],
            Usage = new() { InputTokens = Count(usage, "input_tokens"), OutputTokens = Count(usage, "output_tokens") },
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { ModelId = model, Timestamp = DateTimeOffset.UtcNow, Id = safeHeaders.GetValueOrDefault("x-request-id"), Headers = safeHeaders, Body = body }
        };
    }

    private static string NativeType(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;

    private static (JsonElement State, List<string> Images) MapState(JsonElement state)
    {
        var images = new List<string>();
        var text = new List<string>();
        if (state.ValueKind == JsonValueKind.Array && state.GetArrayLength() > 0 && state.EnumerateArray().All(item =>
            String(item, "role") == "user" && Property(item, "content").ValueKind is JsonValueKind.String or JsonValueKind.Array))
        {
            foreach (var item in state.EnumerateArray())
            {
                var content = Property(item, "content");
                if (content.ValueKind == JsonValueKind.String) text.Add(content.GetString()!);
                else foreach (var part in content.EnumerateArray()) AddPart(part);
            }
        }
        else if (IsPart(state)) AddPart(state);
        else if (state.ValueKind == JsonValueKind.Array && state.EnumerateArray().Any(IsPart))
        {
            foreach (var item in state.EnumerateArray())
                if (IsPart(item)) AddPart(item);
                else text.Add(item.ValueKind == JsonValueKind.String ? item.GetString()! : item.GetRawText());
        }
        else return (state, images); // Structured state that is not a content envelope remains JSON.

        if (text.All(string.IsNullOrWhiteSpace)) throw new ProviderRequestException("SubQ Decisions requires nonempty text state alongside images.");
        return (JsonSerializer.SerializeToElement(string.Join("\n\n", text), Json), images);

        static bool IsPart(JsonElement part) => String(part, "type") is "input_text" or "input_image" or "image_url";
        void AddPart(JsonElement part)
        {
            switch (String(part, "type"))
            {
                case "input_text" when String(part, "text") is { } value: text.Add(value); break;
                case "input_image" when String(part, "image_url") is { } url: images.Add(url); break;
                case "image_url" when String(Property(part, "image_url"), "url") is { } url: images.Add(url); break;
                default: throw new ProviderRequestException("SubQ Decisions supports text and inline image content parts only.");
            }
        }
    }

    private static object MapImages(List<string> images)
    {
        if (images.Count > 4) throw new ProviderRequestException("SubQ Decisions accepts at most four images.");
        var total = 0;
        return images.Select(url =>
        {
            const string prefix = "data:";
            const string suffix = ";base64";
            var comma = url.IndexOf(',');
            if (comma <= prefix.Length + suffix.Length || !url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || !url.AsSpan(0, comma).EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("SubQ Decisions images must be inline base64 data URLs.");
            var mediaType = url[prefix.Length..(comma - suffix.Length)].ToLowerInvariant();
            if (mediaType is not ("image/png" or "image/jpeg" or "image/webp"))
                throw new ProviderRequestException("SubQ Decisions supports PNG, JPEG, and WebP images only.");
            var base64 = url[(comma + 1)..].Trim();
            if (base64.Length / 4L * 3 > MaxImageBytes + 3)
                throw new ProviderRequestException("SubQ Decisions images must be at most 4 MiB each.");
            int length;
            try { length = Convert.FromBase64String(base64).Length; }
            catch (FormatException) { throw new ProviderRequestException("SubQ Decisions image contains invalid base64."); }
            if (length is 0 or > MaxImageBytes)
                throw new ProviderRequestException("SubQ Decisions images must be nonempty and at most 4 MiB each.");
            total += length;
            if (total > MaxTotalImageBytes) throw new ProviderRequestException("SubQ Decisions images must total at most 8 MiB.");
            return new { mediaType, base64 };
        }).ToArray();
    }

    private static DecisionChoiceAnswer ReadChoice(JsonElement answer, DecisionChoiceQuestion question)
    {
        if (String(answer, "choice") is not { } choice || !question.Criteria.ContainsKey(choice))
            throw new JsonException("SubQ returned an unrecognized decision choice.");
        return new() { Choice = choice, Probabilities = Distribution(Property(answer, "probabilities"), question.Criteria.Keys) };
    }

    private static DecisionScoreAnswer ReadScore(JsonElement answer, DecisionScoreQuestion question)
    {
        var value = Property(answer, "score");
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var score) || !double.IsFinite(score)
            || score < 0 || score > question.Criteria.Count - 1)
            throw new JsonException("SubQ score must be within the submitted rubric.");
        return new() { Score = score, Probabilities = Distribution(Property(answer, "probabilities"),
            Enumerable.Range(0, question.Criteria.Count).Select(DecisionRequests.Index)) };
    }

    private static int Count(JsonElement usage, string name)
        => Property(usage, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) && count >= 0 ? count : 0;

    private static double Probability(JsonElement value)
        => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) && number is >= 0 and <= 1
            ? number : throw new JsonException("SubQ decision probabilities must be in [0, 1].");

    private static Dictionary<string, double> Distribution(JsonElement value, IEnumerable<string> keys)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Missing SubQ probability map.");
        var expected = keys.ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!expected.Remove(field.Name) || !result.TryAdd(field.Name, Probability(field.Value)))
                throw new JsonException("Unexpected SubQ probability key.");
        return expected.Count == 0 ? result : throw new JsonException("Incomplete SubQ probability map.");
    }
}
