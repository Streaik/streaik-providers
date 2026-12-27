using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers.LevantoLabs;

public static class LevantoLabsRegistration
{
    public static IServiceCollection AddLevantoLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LevantoLabsProvider.Id, "https://sage.levanto.ai/");
        return services.AddProvider<LevantoLabsProvider>(LevantoLabsProvider.Id);
    }
}

internal sealed class LevantoLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IDecisionsProvider, IModelListingProvider
{
    internal const string Id = "levantolabs";
    private const string Sage = "levanto-sage-v1.3", Latest = "sage-latest";
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        yield return new() { Id = Sage, Name = "Levanto Sage v1.3", Type = "decision", OwnedBy = "LevantoLabs" };
        yield return new() { Id = Latest, Name = "Sage Latest", Type = "decision", OwnedBy = "LevantoLabs" };
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (result, body, _) = await ExecuteAsync(request, null, headers, ct);
        result.AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [Id] = body }, Json) };
        return result;
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var native = DecisionRequests.ToOpenAI(new DecisionRequest { Model = request.Model, State = request.State,
            Questions = request.Questions, MaxOutputTokens = request.MaxOutputTokens, ProviderOptions = request.ProviderOptions }, Id, out var input);
        if (request.Reasoning is { } reasoning)
        {
            var options = native.AdditionalProperties ??= new(StringComparer.Ordinal);
            foreach (var name in options.Keys.Where(name => name.Equals("reasoning", StringComparison.OrdinalIgnoreCase)).ToArray()) options.Remove(name);
            options["reasoning"] = JsonSerializer.SerializeToElement(reasoning switch
            {
                "provider-default" => "auto",
                "none" => "off",
                _ => "on"
            }, Json);
        }
        var state = input ?? DecisionRequests.State(request);
        var (result, body, upstream) = await ExecuteAsync(native, state, headers, ct);
        var answers = request.Questions.Zip(result.Answers).ToDictionary(x => x.First.Key,
            x => OpenAICompatibleDecisions.MapAnswer(x.First.Value, x.Second), StringComparer.Ordinal);
        var sdk = DecisionResults.Sdk(Id, result.Model, body, upstream, answers, result.Usage.InputTokens, result.Usage.OutputTokens);
        if (upstream.GetValueOrDefault("x-request-id") is { } requestId) sdk.Response!.Id = requestId;
        return sdk;
    }

    private async Task<(OpenAIDecisionResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> ExecuteAsync(
        OpenAIDecisionRequest request, JsonElement? rawState, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        DecisionRequests.Validate(request);
        if (request.Model is not (Sage or Latest)) throw new ProviderRequestException("Unknown LevantoLabs Sage model.", 422);
        if (request.PromptCacheKey is not null || request.PromptCacheOptions is not null || request.SafetyIdentifier is not null)
            throw new ProviderRequestException("LevantoLabs does not support OpenAI cache or safety options.", 422);

        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "state", "input", "content", "questions", "question", "stream", "tools", "tool_choice" });
        foreach (var name in options.Keys.Where(name => name is not ("reasoning" or "grounding")
            && (name.Equals("reasoning", StringComparison.OrdinalIgnoreCase) || name.Equals("grounding", StringComparison.OrdinalIgnoreCase))).ToArray())
        {
            var value = options[name];
            options.Remove(name);
            options.TryAdd(name.ToLowerInvariant(), value);
        }
        if (options.TryGetValue("reasoning", out var reasoning) && (reasoning.ValueKind != JsonValueKind.String || reasoning.GetString() is not ("off" or "auto" or "on")))
            throw new ProviderRequestException("LevantoLabs reasoning must be off, auto, or on.");
        var grounded = options.TryGetValue("grounding", out var grounding);
        if (grounded) ValidateGrounding(grounding);
        var (image, context) = ImageInput(request.Input);
        var decide = grounded || image is not null;
        if (decide && (request.Questions is not [OpenAIDecisionPredicateQuestion] || grounded && image is not null))
            throw new ProviderRequestException("LevantoLabs requires one predicate for grounding or image input, and does not combine them.", 422);

        var questions = request.Questions.Select((q, i) => new Question(q.Name ?? "question-" + Index(i), q, Kind(q))).ToArray();
        if (questions.Any(q => string.IsNullOrWhiteSpace(q.Id)) || questions.Select(q => q.Id).Distinct(StringComparer.Ordinal).Count() != questions.Length)
            throw new ProviderRequestException("LevantoLabs requires unique, nonempty question IDs.");
        var state = rawState ?? JsonSerializer.SerializeToElement(request.Input, Json);
        var payload = JsonSerializer.SerializeToNode(options, Json)!.AsObject();
        if (decide)
        {
            var q = questions[0];
            payload["question"] = new JsonObject { ["id"] = q.Id, ["kind"] = "yesno", ["instructions"] = Instructions(q.Source) };
            payload["content"] = image is null ? JsonNode.Parse(state.GetRawText())
                : new JsonObject { ["kind"] = "image", ["media"] = image };
            if (image is not null && context is not null) payload["content"]!["text"] = context;
        }
        else
        {
            payload["model"] = request.Model;
            payload["state"] = JsonNode.Parse(state.GetRawText());
            var mapped = new JsonObject();
            foreach (var q in questions)
            {
                var item = new JsonObject { ["type"] = q.Kind, ["instructions"] = Instructions(q.Source) };
                if (q.Source is OpenAIDecisionChoiceQuestion choice)
                {
                    var criteria = new JsonObject();
                    for (var i = 0; i < choice.Choices.Count; i++) criteria["option-" + Index(i)] = choice.Choices[i].Description;
                    item["criteria"] = criteria;
                }
                if (q.Source is OpenAIDecisionScoreQuestion score)
                    item["criteria"] = JsonSerializer.SerializeToNode(score.Levels.Select(level => level.Description ?? level.Label), Json);
                mapped[q.Id] = item;
            }
            payload["questions"] = mapped;
        }

        var key = MediaHttp.RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, decide ? "decide" : "v1/systemone", payload,
            h => h.Authorization = new("Bearer", key), headers, Json, ct);
        var safeBody = NativeMediaOptions.SafeResult(body, key);
        var safeHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream)
            .Where(header => header.Value?.Contains(key, StringComparison.Ordinal) != true)
            .ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase);
        return (decide ? MapDecide(safeBody, questions[0]) : MapBatch(safeBody, questions), safeBody, safeHeaders);
    }

    private sealed record Question(string Id, OpenAIDecisionQuestion Source, string Kind);
    private static string Index(int i) => i.ToString(CultureInfo.InvariantCulture);
    private static string Instructions(OpenAIDecisionQuestion q) => q.InstructionContent.Text
        ?? throw new ProviderRequestException("LevantoLabs requires text instructions.", 422);
    private static string Kind(OpenAIDecisionQuestion q) => q switch
    {
        OpenAIDecisionPredicateQuestion => "noul",
        OpenAIDecisionChoiceQuestion { Choices.Count: >= 2 and <= 120 } => "choice",
        OpenAIDecisionScoreQuestion { Levels.Count: >= 2 and <= 26 } => "score",
        _ => throw new ProviderRequestException("LevantoLabs requires 2–120 choices or 2–26 score levels.", 422)
    };

    private static void ValidateGrounding(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("LevantoLabs grounding must be an object.");
        foreach (var property in value.EnumerateObject())
            if (property.Name == "trigger" && (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not ("never" or "low_confidence" or "always"))
                || property.Name == "confidence_floor" && (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetDouble(out var floor) || !double.IsFinite(floor) || floor is < 0 or > 1))
                throw new ProviderRequestException($"Invalid LevantoLabs grounding.{property.Name}.");
    }

    private static (string? Image, string? Context) ImageInput(OpenAIDecisionInput input)
    {
        var messages = input.Items ?? [];
        if (messages.Any(item => item is not OpenAIDecisionInputMessage))
            throw new ProviderRequestException("LevantoLabs does not support decision tool history.", 422);
        var parts = messages.Cast<OpenAIDecisionInputMessage>().SelectMany(m => m.Content.Parts ?? []).ToArray();
        var images = parts.OfType<OpenAIDecisionInputImage>().ToArray();
        if (images.Length == 0) return (null, null);
        if (images is not [{ ImageUrl: { } image }] || !InlineImage(image)
            || !(image.StartsWith("data:image/png;", StringComparison.OrdinalIgnoreCase) || image.StartsWith("data:image/jpeg;", StringComparison.OrdinalIgnoreCase)
                || image.StartsWith("data:image/webp;", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("LevantoLabs accepts one inline PNG, JPEG, or WebP image.", 422);
        var text = messages.Cast<OpenAIDecisionInputMessage>().SelectMany(m => m.Content.Text is { } t ? [t]
            : (m.Content.Parts ?? []).OfType<OpenAIDecisionInputText>().Select(p => p.Text)).ToArray();
        return (image, text.Length == 0 ? null : string.Join('\n', text));
    }

    private static bool InlineImage(string image)
    {
        var marker = image.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
        return marker > 0 && System.Buffers.Text.Base64.IsValid(image.AsSpan(marker + 8), out var count) && count > 0;
    }

    private static OpenAIDecisionResponse MapDecide(JsonElement body, Question selected)
    {
        var result = Property(body, "result");
        var answer = Property(result, "answer");
        if (String(body, "id") != selected.Id || !(answer.ValueKind == JsonValueKind.Null || String(result, "answer") is "yes" or "no"))
            throw new JsonException("LevantoLabs returned an invalid Sage answer.");
        var meta = Property(body, "meta");
        return Result(RequiredModel(meta), [new OpenAIDecisionPredicateAnswer { Name = selected.Source.Name,
            Probability = Probability(Property(result, "probability")) }], Property(meta, "usage").ValueKind == JsonValueKind.Object ? Usage(meta) : (0, 0));
    }

    private static OpenAIDecisionResponse MapBatch(JsonElement body, Question[] expected)
    {
        var answers = Property(body, "answers");
        if (answers.ValueKind != JsonValueKind.Object || answers.EnumerateObject().Count() != expected.Length)
            throw new JsonException("LevantoLabs requires one answer per question.");
        return Result(RequiredModel(body), expected.Select(q => MapAnswer(q, Property(answers, q.Id))).ToArray(), Usage(body));
    }

    private static OpenAIDecisionAnswer MapAnswer(Question q, JsonElement answer)
    {
        if (String(answer, "type") != q.Kind) throw new JsonException("LevantoLabs answer does not match the question type.");
        if (q.Source is OpenAIDecisionPredicateQuestion)
            return new OpenAIDecisionPredicateAnswer { Name = q.Source.Name, Probability = Probability(Property(answer, "noul")) };
        var raw = Property(answer, "probabilities");
        if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Missing LevantoLabs probabilities.");
        var values = raw.EnumerateObject().Select(p => (p.Name, Probability(p.Value)));
        var confidence = Probability(Property(answer, "confidence"));
        if (q.Source is OpenAIDecisionChoiceQuestion choice)
        {
            var keys = Enumerable.Range(0, choice.Choices.Count).Select(i => "option-" + Index(i)).ToArray();
            var probabilities = Distribution(values, keys);
            var selected = Array.IndexOf(keys, String(answer, "choice"));
            if (selected < 0 || probabilities.Values.Max() - probabilities[keys[selected]] > 1e-6 || Math.Abs(confidence - probabilities.Values.Max()) > 1e-6)
                throw new JsonException("Invalid LevantoLabs choice or confidence.");
            return new OpenAIDecisionChoiceAnswer { Name = q.Source.Name, Choice = choice.Choices[selected].Value, Confidence = confidence,
                Probabilities = keys.Select((key, i) => new OpenAIDecisionChoiceProbability { Value = choice.Choices[i].Value, Probability = probabilities[key] }).ToArray() };
        }
        var score = (OpenAIDecisionScoreQuestion)q.Source;
        var levels = Enumerable.Range(0, score.Levels.Count).ToArray();
        var distribution = Distribution(values, levels.Select(Index));
        var number = Number(Property(answer, "score"));
        if (number < 0 || number > levels.Length - 1 || Math.Abs(number - levels.Sum(i => i * distribution[Index(i)])) > 1e-6
            || Math.Abs(confidence - distribution.Values.Max()) > 1e-6) throw new JsonException("Invalid LevantoLabs score or confidence.");
        return new OpenAIDecisionScoreAnswer { Name = q.Source.Name, Score = number, Confidence = confidence,
            Probabilities = levels.Select(i => new OpenAIDecisionScoreProbability { Label = score.Levels[i].Label, Value = i, Probability = distribution[Index(i)] }).ToArray() };
    }

    private static OpenAIDecisionResponse Result(string model, OpenAIDecisionAnswer[] answers, (int Input, int Output) usage)
        => new() { Model = model, Answers = answers, Usage = new() { InputTokens = usage.Input, OutputTokens = usage.Output, TotalTokens = checked(usage.Input + usage.Output) } };
}
