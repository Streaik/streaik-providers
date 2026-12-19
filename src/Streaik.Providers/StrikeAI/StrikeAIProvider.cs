using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;
using static Streaik.Providers.Decisions.DecisionRequests;

namespace Streaik.Providers.StrikeAI;

public static class StrikeAIRegistration
{
    public static IServiceCollection AddStrikeAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, StrikeAIProvider.Id, "https://strike-ai.eu/v1/");
        return services.AddProvider<StrikeAIProvider>(StrikeAIProvider.Id);
    }
}

internal sealed class StrikeAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IDecisionsProvider
{
    internal const string Id = "strikeai";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "state", "input", "questions", "stream", "safety_identifier", "prompt_cache_key", "prompt_cache_options" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct);
        var data = Property(body, "data");
        if (data.ValueKind != JsonValueKind.Array) throw new JsonException("StrikeAI model discovery requires a data array.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var model = item.Deserialize<Model>(Json) ?? throw new JsonException("Invalid StrikeAI model.");
            if (string.IsNullOrWhiteSpace(model.Id) || !seen.Add(model.Id)) throw new JsonException("Invalid or duplicate StrikeAI model ID.");
            if (string.IsNullOrWhiteSpace(model.Name)) model.Name = model.Id;
            if (string.IsNullOrWhiteSpace(model.OwnedBy)) model.OwnedBy = "strike";
            model.Type = "decision";
            if (item.TryGetProperty("max_context_tokens", out var context))
                model.ContextWindow = context.ValueKind == JsonValueKind.Number && context.TryGetInt32(out var tokens) && tokens > 0
                    ? tokens : throw new JsonException("Invalid StrikeAI model context limit.");
            yield return model;
        }
    }

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendAsync(request, NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls), headers, ct);

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null)
            throw new ProviderRequestException("StrikeAI does not support safety identifiers or prompt cache controls.", 422);
        if (request.Input.Items?.OfType<OpenAIDecisionInputMessage>().Any(message =>
            message.Content.Parts?.Any(part => part is OpenAIDecisionInputImage) == true) == true)
            throw new ProviderRequestException("StrikeAI does not support image inputs.", 422);

        var mapped = new DecisionRequest { Model = request.Model, State = new(JsonSerializer.SerializeToElement(request.Input, Json)) };
        for (var i = 0; i < request.Questions.Count; i++)
        {
            var question = request.Questions[i];
            DecisionQuestion item = question switch
            {
                OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion(),
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion { Criteria = choice.Choices.Select((option, j) =>
                    KeyValuePair.Create(OptionId(j), Describe(option.Value.Value.GetRawText(), option.Description))).ToDictionary() },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion { Criteria = score.Levels
                    .Select(level => Describe(level.Label, level.Description)).ToArray() },
                _ => throw new ProviderRequestException("Unsupported StrikeAI decision question.", 422)
            };
            item.Instructions = new(question.InstructionContent.Text ?? throw new ProviderRequestException("StrikeAI requires text instructions.", 422));
            mapped.Questions.Add(QuestionId(i), item);
        }

        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        if (options.TryGetValue("return_raw_probabilities", out var flag) && flag.ValueKind != JsonValueKind.True)
            throw new ProviderRequestException("OpenAI Decisions requires return_raw_probabilities to be true.", 422);
        options["return_raw_probabilities"] = JsonSerializer.SerializeToElement(true);
        var result = await SendAsync(mapped, options, headers, ct);
        var raw = result.ProviderMetadata![Id];
        var (input, output) = Usage(raw);
        return new()
        {
            Model = RequiredModel(raw),
            Answers = request.Questions.Select((question, i) => ToOpenAIAnswer(question, result.Answers[QuestionId(i)],
                Property(Property(raw, "answers"), QuestionId(i)))).ToArray(),
            Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = checked(input + output) },
            AdditionalProperties = new()
            {
                ["providerMetadata"] = JsonSerializer.SerializeToElement(result.ProviderMetadata, Json),
                ["response"] = JsonSerializer.SerializeToElement(result.Response, Json)
            }
        };
    }

    private async Task<DecisionResponse> SendAsync(DecisionRequest request, Dictionary<string, JsonElement> options,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        Validate(request);
        if (request.Questions.Count > 32) throw new ProviderRequestException("StrikeAI accepts at most 32 questions.", 422);
        if (request.StateFormat == "sdk" && request.State!.Value.ValueKind == JsonValueKind.Array
            && request.State.Value.EnumerateArray().Any(part => String(part, "type") == "file"))
            throw new ProviderRequestException("StrikeAI does not accept SDK file input.", 422);
        if (options.TryGetValue("return_raw_probabilities", out var flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ProviderRequestException("StrikeAI return_raw_probabilities must be a boolean.");

        var payload = new Dictionary<string, object>
        {
            ["model"] = request.Model, ["state"] = State(request, allowImages: false),
            ["questions"] = request.Questions.ToDictionary(entry => entry.Key, entry => NativeQuestion(entry.Value), StringComparer.Ordinal)
        };
        if (options.Count != 0) payload["options"] = options;
        var key = MediaHttp.RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "systemone", payload, NativeHttp.Bearer(key), headers, Json, ct);
        body = NativeMediaOptions.SafeResult(body, key);
        var raw = Property(body, "answers");
        if (string.IsNullOrWhiteSpace(String(body, "id")) || raw.ValueKind != JsonValueKind.Object
            || raw.EnumerateObject().Count() != request.Questions.Count
            || raw.EnumerateObject().Select(answer => answer.Name).Distinct(StringComparer.Ordinal).Count() != request.Questions.Count)
            throw new JsonException("StrikeAI requires a response ID and one answer per question.");
        var answers = request.Questions.ToDictionary(entry => entry.Key, entry => ReadAnswer(entry.Value, Property(raw, entry.Key)), StringComparer.Ordinal);
        var (input, output) = Usage(body);
        if (input > int.MaxValue - output) throw new JsonException("Invalid StrikeAI total token count.");
        return Sdk(Id, RequiredModel(body), body, NativeHttp.SafeResponseMetadataHeaders(upstream), answers, input, output);
    }

    private static object NativeQuestion(DecisionQuestion question)
    {
        if (question.Instructions?.Value is not { ValueKind: JsonValueKind.String } instructions || string.IsNullOrWhiteSpace(instructions.GetString()))
            throw new ProviderRequestException("StrikeAI requires nonempty text instructions.", 422);
        var wire = new Dictionary<string, object> { ["type"] = Type(question), ["instructions"] = instructions };
        switch (question)
        {
            case DecisionBooleanQuestion { Criteria: null }: break;
            case DecisionChoiceQuestion choice when choice.Criteria.Count is >= 2 and <= 255 && !choice.Criteria.Keys.Any(string.IsNullOrWhiteSpace)
                && choice.Criteria.Values.All(v => v is null || v.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null):
                wire["criteria"] = choice.Criteria; break;
            case DecisionScoreQuestion score when score.Criteria.Count is >= 2 and <= 10
                && score.Criteria.All(v => v?.Value.ValueKind == JsonValueKind.String):
                wire["criteria"] = score.Criteria; break;
            default: throw new ProviderRequestException("Invalid StrikeAI criteria: predicates take no criteria, choices take 2–255 text options, and scores take 2–10 text levels.", 422);
        }
        return wire;
    }

    private static DecisionAnswer ReadAnswer(DecisionQuestion question, JsonElement raw)
    {
        if (String(raw, "type") != Type(question)) throw new JsonException("StrikeAI answer type does not match the question.");
        if (question is DecisionBooleanQuestion) return new DecisionBooleanAnswer { Probability = Probability(Property(raw, "noul")) };
        _ = Probability(Property(raw, "confidence"));
        if (question is DecisionChoiceQuestion choice)
        {
            var selected = String(raw, "choice");
            var probabilities = DistributionOrNull(raw, choice.Criteria.Keys);
            if (selected is null || !choice.Criteria.ContainsKey(selected) || probabilities is not null && probabilities[selected] + 1e-6 < probabilities.Values.Max())
                throw new JsonException("Invalid StrikeAI choice.");
            return new DecisionChoiceAnswer { Choice = selected, Probabilities = probabilities };
        }
        var score = (DecisionScoreQuestion)question;
        var levels = Enumerable.Range(0, score.Criteria.Count).Select(Index).ToArray();
        var distribution = DistributionOrNull(raw, levels);
        var value = Number(Property(raw, "score"));
        if (value < 0 || value > levels.Length - 1 || distribution is not null && Math.Abs(value - levels.Select((k, i) => distribution[k] * i).Sum()) > 1e-6)
            throw new JsonException("Invalid StrikeAI probability-weighted score.");
        return new DecisionScoreAnswer { Score = value, Probabilities = distribution };
    }

    private static OpenAIDecisionAnswer ToOpenAIAnswer(OpenAIDecisionQuestion question, DecisionAnswer answer, JsonElement raw)
    {
        OpenAIDecisionAnswer mapped = (question, answer) switch
        {
            (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer value) => new OpenAIDecisionPredicateAnswer { Probability = value.Probability },
            (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer { Probabilities: { } probabilities } value) => new OpenAIDecisionChoiceAnswer
            {
                Choice = choice.Choices.Select((option, i) => (option, id: OptionId(i))).Single(option => option.id == value.Choice).option.Value,
                Confidence = Probability(Property(raw, "confidence")), Probabilities = choice.Choices.Select((option, i) =>
                    new OpenAIDecisionChoiceProbability { Value = option.Value, Probability = probabilities[OptionId(i)] }).ToArray()
            },
            (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer { Probabilities: { } probabilities } value) => new OpenAIDecisionScoreAnswer
            {
                Score = value.Score, Confidence = Probability(Property(raw, "confidence")), Probabilities = score.Levels.Select((level, i) =>
                    new OpenAIDecisionScoreProbability { Label = level.Label, Value = i, Probability = probabilities[Index(i)] }).ToArray()
            },
            _ => throw new JsonException("StrikeAI omitted the probability distribution required by OpenAI Decisions.")
        };
        mapped.Name = question.Name;
        return mapped;
    }

    private static Dictionary<string, double>? DistributionOrNull(JsonElement raw, IEnumerable<string> keys)
        => Property(raw, "probabilities") switch
        {
            { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
            { ValueKind: JsonValueKind.Object } map => Distribution(map.EnumerateObject().Select(p => (p.Name, Probability(p.Value))), keys),
            _ => throw new JsonException("Expected a StrikeAI probability map.")
        };

    private static string Type(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;
    private static string QuestionId(int i) => "question-" + Index(i);
    private static string OptionId(int i) => "option-" + Index(i);
    private static DecisionInput? Describe(string label, string? description) => new(string.IsNullOrEmpty(description) ? label : $"{label}: {description}");
}
