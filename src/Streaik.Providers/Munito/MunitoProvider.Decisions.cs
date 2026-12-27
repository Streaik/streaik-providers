using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Munito;

internal sealed partial class MunitoProvider : IDecisionsProvider
{
    private static readonly HashSet<string> DecisionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "state", "input", "images", "questions", "stream" };

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.Questions.Count > 64 || request.SafetyIdentifier is { Length: > 128 }
            || request.Questions.Any(question => question is OpenAIDecisionChoiceQuestion { Choices.Count: < 2 or > 255 }
                or OpenAIDecisionScoreQuestion { Levels.Count: < 2 or > 10 }))
            throw new ProviderRequestException("Munito accepts up to 64 questions, 2–255 choices, 2–10 score levels, and a 128-character safety identifier.");
        var images = (request.Input.Items ?? []).OfType<OpenAIDecisionInputMessage>()
            .SelectMany(message => message.Content.Parts ?? []).OfType<OpenAIDecisionInputImage>().Select(image => image.ImageUrl).ToArray();
        ValidateImages(request.Model, images);
        var body = NativeOptionsPayload.Build(request, Id, DecisionRequests.Json, mediaOptions: true);
        var endpoint = Endpoint(body, "decisions");
        using var client = CreateClient();
        return await NativeHttp.PostAsync<object, OpenAIDecisionResponse>(client, endpoint, body, Bearer(ApiKey()), headers, DecisionRequests.Json, ct);
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.Questions.Count > 64) throw new ProviderRequestException("Munito supports up to 64 decision questions.");
        var fields = ReadScoped(Id, request.ProviderOptions, DecisionControls);
        var endpoint = Endpoint(fields, "systemone");
        var (state, images) = request.State is [DecisionJsonPart json] ? (json.Value, new List<string>())
            : ExtractState(DecisionRequests.State(request));
        ValidateImages(request.Model, images);
        var warnings = new List<object>();
        var questions = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (id, question) in request.Questions)
        {
            object? criteria = question switch
            {
                DecisionBooleanQuestion boolean => boolean.Criteria,
                DecisionChoiceQuestion { Criteria.Count: >= 2 and <= 255 } choice => choice.Criteria,
                DecisionScoreQuestion { Criteria.Count: >= 2 and <= 10 } score when score.Criteria.All(level => level is not null) => score.Criteria,
                _ => throw new ProviderRequestException("Munito requires 2–255 choices or 2–10 score levels.")
            };
            if (request.Model.Equals(Cygnet, StringComparison.OrdinalIgnoreCase) && question is DecisionChoiceQuestion { Criteria.Count: > 20 })
                warnings.Add(new { type = "other", message = $"Question '{id}' needs multiple Cygnet passes; the probability semantics differ." });
            var wire = new Dictionary<string, object?> { ["type"] = question is DecisionBooleanQuestion ? "noul" : question.Type,
                ["instructions"] = question.Instructions };
            if (criteria is not null) wire["criteria"] = criteria;
            questions[id] = wire;
        }
        Set(fields, "model", request.Model);
        Set(fields, "state", state);
        Set(fields, "questions", questions);
        if (images.Count > 0) Set(fields, "images", images);
        if (headers.TryGetValue(ServiceTier, out var tier) && tier is not ("priority" or "standard" or "flex"))
            throw new ProviderRequestException("Munito service tier must be priority, standard or flex.");

        using var client = CreateClient();
        var key = ApiKey();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, endpoint, fields, Bearer(key), headers, Json, ct);
        var answers = request.Questions.ToDictionary(item => item.Key, item => ReadDecision(Property(Property(raw, "answers"), item.Key), item.Value));
        var usage = Property(raw, "usage");
        return DecisionResults.Sdk(Id, request.Model, SafeResult(raw, key), responseHeaders, answers,
            Count(usage, "input_tokens"), Count(usage, "output_tokens"), warnings);
    }

    private static DecisionAnswer ReadDecision(JsonElement raw, DecisionQuestion question)
    {
        var type = String(raw, "type");
        if (question is DecisionBooleanQuestion && type == "noul")
            return new DecisionBooleanAnswer { Probability = DecisionResults.Probability(Property(raw, "noul")) };
        if (question is DecisionChoiceQuestion choice && type == "choice" && String(raw, "choice") is { } selected && choice.Criteria.ContainsKey(selected))
            return new DecisionChoiceAnswer { Choice = selected, Probabilities = Distribution(raw, choice.Criteria.Keys) };
        if (question is DecisionScoreQuestion score && type == "score")
        {
            var value = DecisionResults.Number(Property(raw, "score"));
            if (value < 0 || value > score.Criteria.Count - 1) throw new JsonException("Munito returned a score outside the rubric.");
            return new DecisionScoreAnswer { Score = value, Probabilities = Distribution(raw, Enumerable.Range(0, score.Criteria.Count).Select(DecisionRequests.Index)) };
        }
        throw new JsonException("Munito returned an answer that does not match the question.");
    }

    private static Dictionary<string, double> Distribution(JsonElement raw, IEnumerable<string> options)
        => Property(raw, "probabilities") is { ValueKind: JsonValueKind.Object } map
            ? DecisionResults.Distribution(map.EnumerateObject().Select(pair => (pair.Name, DecisionResults.Probability(pair.Value))), options)
            : throw new JsonException("Munito did not return a probability distribution.");

    private static int Count(JsonElement raw, string name) => Property(raw, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var count) && count >= 0 ? count : 0;

    private static (JsonElement State, List<string> Images) ExtractState(JsonElement state)
    {
        var texts = new List<string>();
        var images = new List<string>();
        if (state.ValueKind == JsonValueKind.Array && state.GetArrayLength() > 0 && state.EnumerateArray().All(item => String(item, "role") == "user"))
        {
            foreach (var item in state.EnumerateArray())
            {
                var content = Property(item, "content");
                if (content.ValueKind == JsonValueKind.String) texts.Add(content.GetString()!);
                else if (content.ValueKind == JsonValueKind.Array) foreach (var part in content.EnumerateArray()) Collect(part);
                else throw new ProviderRequestException("Munito decision messages require text or image content.");
            }
        }
        else if (IsPart(state)) Collect(state);
        else if (state.ValueKind == JsonValueKind.Array && state.EnumerateArray().Any(IsPart))
        {
            foreach (var part in state.EnumerateArray())
                if (IsPart(part)) Collect(part);
                else texts.Add(Field(part));
        }
        else return (state, images);

        if (texts.All(string.IsNullOrWhiteSpace)) throw new ProviderRequestException("Munito decision state requires text alongside images.");
        return (JsonSerializer.SerializeToElement(string.Join("\n\n", texts)), images);

        static bool IsPart(JsonElement part) => String(part, "type") is "input_text" or "input_image" or "image_url";
        void Collect(JsonElement part)
        {
            switch (String(part, "type"))
            {
                case "input_text" when String(part, "text") is { } text: texts.Add(text); break;
                case "input_image" when String(part, "image_url") is { } image: images.Add(image); break;
                case "image_url" when String(Property(part, "image_url"), "url") is { } image: images.Add(image); break;
                default: throw new ProviderRequestException("Munito decision input accepts text and inline images only.");
            }
        }
    }

    private static void ValidateImages(string model, IReadOnlyList<string> images)
    {
        if (images.Count == 0) return;
        if (model.Equals(Cygnet, StringComparison.OrdinalIgnoreCase) || images.Count > 8)
            throw new ProviderRequestException("Munito accepts up to eight decision images; Cygnet is text only.");
        foreach (var image in images)
        {
            var comma = image.IndexOf(',');
            if (comma < 0 || image[..comma].ToLowerInvariant() is not ("data:image/png;base64" or "data:image/jpeg;base64" or "data:image/gif;base64" or "data:image/webp;base64"))
                throw new ProviderRequestException("Munito decision images must be PNG, JPEG, GIF or WebP data URLs.");
            if ((image.Length - comma - 1) / 4L * 3 > 10 * 1024 * 1024 + 2)
                throw new ProviderRequestException("Munito decision images must be at most 10 MB.", 413);
            if (EmbeddedAttachment.FromDataUrl(image, null).Bytes.Length > 10 * 1024 * 1024)
                throw new ProviderRequestException("Munito decision images must be at most 10 MB.", 413);
        }
    }
}
