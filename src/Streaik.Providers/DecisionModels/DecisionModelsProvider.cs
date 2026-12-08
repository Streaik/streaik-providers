using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers;

public static class DecisionModelsProviderRegistration
{
    public static IServiceCollection AddDecisionModels(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DecisionModelsProvider.Id, "https://api.decisionmodels.io/v1/");
        return services.AddProvider<DecisionModelsProvider>(DecisionModelsProvider.Id, "S1-Region");
    }
}

internal sealed class DecisionModelsProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider, IDecisionsProvider
{
    internal const string Id = "decisionmodels";
    private const int MaxImageBytes = 4 * 1024 * 1024;
    private const string RegionHeader = "S1-Region";
    private static readonly JsonSerializerOptions Json = DecisionRequests.Json;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct);
        if (Property(raw, "data") is not { ValueKind: JsonValueKind.Array } data) throw new JsonException("Decision Models requires a model data array.");
        foreach (var item in data.EnumerateArray())
        {
            var model = String(item, "id");
            if (string.IsNullOrWhiteSpace(model)) throw new JsonException("Decision Models returned a model without an ID.");
            yield return new Model { Id = model, Name = String(item, "name") ?? model, Type = "decision", OwnedBy = String(item, "owned_by") ?? "Decision Models",
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = ReadSize(item, "max_input_tokens") ?? ReadSize(item, "context_window"),
                Tags = MediaHttp.Array(Property(item, "tags")).Where(tag => tag.ValueKind == JsonValueKind.String).Select(tag => tag.GetString()!).ToArray() };
        }
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        var options = request.AdditionalProperties;
        if (options?.Keys.Any(name => name != "providerOptions") == true) throw new ProviderRequestException("Unsupported Decision Models request options.");
        var region = options?.TryGetValue("providerOptions", out var scoped) == true
            ? ReadRegion(Property(RequireObject(scoped, "providerOptions"), Id)) : null;
        var result = await SendAsync(request, region, sdkQuestions: null, headers, ct);
        return new() { Model = result.Model, Answers = result.Answers,
            Usage = new() { InputTokens = result.Input, OutputTokens = result.Output, TotalTokens = result.Input + result.Output },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [Id] = result.Body }) } };
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var mapped = DecisionRequests.ToOpenAI(request, Id, out _);
        var options = mapped.AdditionalProperties;
        if (options?.Keys.Any(name => name != "region") == true) throw new ProviderRequestException("Decision Models only supports the region provider option.");
        var region = options?.TryGetValue("region", out var value) == true ? NormalizeRegion(value) : null;
        var result = await SendAsync(mapped, region, request.Questions, headers, ct);
        var answers = result.Answers.ToDictionary(answer => answer.Name!, answer =>
            request.Questions[answer.Name!] is DecisionBooleanQuestion && answer is OpenAIDecisionPredicateAnswer predicate
                ? new DecisionBooleanAnswer { Probability = predicate.Probability }
                : OpenAICompatibleDecisions.MapAnswer(request.Questions[answer.Name!], answer), StringComparer.Ordinal);
        return Sdk(Id, request.Model, result.Body, result.Headers, answers, result.Input, result.Output);
    }

    private async Task<NativeResult> SendAsync(OpenAIDecisionRequest request, string? region,
        IReadOnlyDictionary<string, DecisionQuestion>? sdkQuestions, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null)
            throw new ProviderRequestException("Decision Models does not support safety identifiers or prompt caching.");
        var (state, images) = Input(request.Input);
        if (string.IsNullOrWhiteSpace(state)) throw new ProviderRequestException("Decision Models requires nonempty text state.");
        ValidateInput(request.Model, state, images, request.Questions.Count);
        var questions = request.Questions.Select((question, i) => new Question("question-" + DecisionRequests.Index(i), question,
            question.Name is { } name && sdkQuestions?.GetValueOrDefault(name) is DecisionBooleanQuestion boolean ? boolean.Criteria : null)).ToArray();
        var nativeQuestions = new JsonObject();
        foreach (var question in questions) nativeQuestions[question.Id] = QuestionBody(question, request.Model);
        var body = new JsonObject { ["model"] = request.Model, ["state"] = state, ["questions"] = nativeQuestions };
        if (images.Count == 1) body["images"] = new JsonArray(JsonValue.Create(images[0]));

        var sentHeaders = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        if (sentHeaders.TryGetValue(RegionHeader, out var headerRegion))
        {
            var normalized = NormalizeRegion(headerRegion);
            if (region is not null && region != normalized) throw new ProviderRequestException("S1-Region conflicts with the Decision Models region option.");
            region = normalized;
        }
        if (region is not null) sentHeaders[RegionHeader] = region;
        var key = MediaHttp.RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (raw, upstreamHeaders) = await NativeHttp.PostJsonAsync(client, images.Count == 0 ? "systemone" : "multimodal",
            body, NativeHttp.Bearer(key), sentHeaders, Json, ct);
        var model = RequiredModel(raw);
        var nativeAnswers = Property(raw, "answers");
        if (nativeAnswers.ValueKind != JsonValueKind.Object || nativeAnswers.EnumerateObject().Count() != questions.Length
            || nativeAnswers.EnumerateObject().Select(answer => answer.Name).Distinct(StringComparer.Ordinal).Count() != questions.Length)
            throw new JsonException("Decision Models must return one answer per question.");
        var answers = questions.Select(q => ReadAnswer(Property(nativeAnswers, q.Id), q)).ToArray();
        var (input, output) = Usage(raw);
        if (input > int.MaxValue - output) throw new JsonException("Invalid Decision Models usage total.");
        return new(model, NativeMediaOptions.SafeResult(raw, key), NativeHttp.SafeResponseMetadataHeaders(upstreamHeaders), answers, input, output);
    }

    private static JsonObject QuestionBody(Question question, string model)
    {
        var native = new JsonObject { ["type"] = question.Type, ["instructions"] = Text(question.Contract.InstructionContent!) };
        if (question.Boolean is { } boolean) native["criteria"] = JsonSerializer.SerializeToNode(boolean, Json);
        else if (question.Contract is OpenAIDecisionChoiceQuestion choice)
        {
            ValidateCriteria(model, choice.Choices.Count);
            var criteria = new JsonObject();
            for (var i = 0; i < choice.Choices.Count; i++) criteria[question.OptionIds[i]] = choice.Choices[i].Description;
            native["criteria"] = criteria;
        }
        else if (question.Contract is OpenAIDecisionScoreQuestion score)
        {
            ValidateCriteria(model, score.Levels.Count);
            native["criteria"] = new JsonArray(score.Levels.Select(level => (JsonNode?)JsonValue.Create(
                string.IsNullOrWhiteSpace(level.Description) ? level.Label : $"{level.Label}: {level.Description}")).ToArray());
        }
        return native;
    }

    private static OpenAIDecisionAnswer ReadAnswer(JsonElement raw, Question question)
    {
        if (String(raw, "type") != question.Type) throw new JsonException("Decision Models returned a mismatched answer type.");
        OpenAIDecisionAnswer answer;
        if (question.Type == "noul") answer = new OpenAIDecisionPredicateAnswer { Probability = Probability(Property(raw, "noul")) };
        else if (question.Contract is OpenAIDecisionChoiceQuestion choice)
        {
            var index = System.Array.IndexOf(question.OptionIds, String(raw, "choice"));
            if (index < 0) throw new JsonException("Decision Models selected an unknown choice.");
            var distribution = ReadDistribution(raw, question.OptionIds);
            answer = new OpenAIDecisionChoiceAnswer { Choice = choice.Choices[index].Value, Confidence = Probability(Property(raw, "confidence")),
                Probabilities = choice.Choices.Select((option, i) => new OpenAIDecisionChoiceProbability
                    { Value = option.Value, Probability = distribution[question.OptionIds[i]] }).ToArray() };
        }
        else if (question.Contract is OpenAIDecisionScoreQuestion score)
        {
            var value = Number(Property(raw, "score"));
            if (value < 0 || value > score.Levels.Count - 1) throw new JsonException("Decision Models score is outside its rubric.");
            var keys = Enumerable.Range(0, score.Levels.Count).Select(DecisionRequests.Index).ToArray();
            var distribution = ReadDistribution(raw, keys);
            answer = new OpenAIDecisionScoreAnswer { Score = value, Confidence = Probability(Property(raw, "confidence")),
                Probabilities = keys.Select((key, i) => new OpenAIDecisionScoreProbability { Label = key, Value = i, Probability = distribution[key] }).ToArray() };
        }
        else throw new JsonException("Unsupported Decision Models answer.");
        answer.Name = question.Contract.Name;
        return answer;
    }

    private static Dictionary<string, double> ReadDistribution(JsonElement answer, string[] keys)
        => Property(answer, "probabilities") is { ValueKind: JsonValueKind.Object } probabilities
            ? Distribution(probabilities.EnumerateObject().Select(pair => (pair.Name, Probability(pair.Value))), keys)
            : throw new JsonException("Decision Models did not return a probability distribution.");

    private static (string State, List<string> Images) Input(OpenAIDecisionInput input)
    {
        if (input.Text is { } text) return (text, []);
        var texts = new List<string>();
        var images = new List<string>();
        foreach (var item in input.Items ?? [])
        {
            if (item is not OpenAIDecisionInputMessage { Phase: null, Content: { } content })
                throw new ProviderRequestException("Decision Models does not support tool history or message phases.");
            if (content.Text is { } message) { texts.Add(message); continue; }
            foreach (var part in content.Parts ?? [])
                if (part is OpenAIDecisionInputText { PromptCacheBreakpoint: null } partText) texts.Add(partText.Text);
                else if (part is OpenAIDecisionInputImage { Detail: null, PromptCacheBreakpoint: null } image) images.Add(image.ImageUrl);
                else throw new ProviderRequestException("Decision Models supports text and inline images without detail or prompt cache controls.");
        }
        return (string.Join("\n\n", texts), images);
    }

    private static string Text(OpenAIDecisionQuestionInstructions content)
    {
        if (content.Text is { } text) return text;
        if (content.Parts is { Count: > 0 } parts && parts.All(part => part is OpenAIDecisionInputText { PromptCacheBreakpoint: null }))
            return string.Join("\n\n", parts.Cast<OpenAIDecisionInputText>().Select(part => part.Text));
        throw new ProviderRequestException("Decision Models question instructions must be text without prompt cache controls.");
    }

    private static void ValidateInput(string model, string state, List<string> images, int questionCount)
    {
        var vision = Starts(model, "s1-vision");
        var multiple = MultipleQuestions(model);
        var limit = multiple ? 3 : 1;
        if (questionCount > limit) throw new ProviderRequestException($"Decision Models model '{model}' accepts at most {limit} question(s).");
        var maxBytes = multiple ? 8192 * 8 : vision || Starts(model, "s1-fast") || IsQuyet(model) ? 8000 * 8 : int.MaxValue;
        if (JsonSerializer.SerializeToUtf8Bytes(state, Json).Length > maxBytes)
            throw new ProviderRequestException($"Decision Models model '{model}' accepts up to {maxBytes} bytes of state.", 413);
        if (images.Count == 0) return;
        if (!vision || images.Count != 1) throw new ProviderRequestException("Only Decision Models vision models accept an image, with one image per request.");
        var image = images[0];
        var comma = image.IndexOf(',');
        if (comma < 0 || image[..comma].ToLowerInvariant() is not ("data:image/png;base64" or "data:image/jpeg;base64" or "data:image/webp;base64"))
            throw new ProviderRequestException("Decision Models images must be PNG, JPEG or WebP base64 data URLs.");
        if ((image.Length - comma - 1) / 4L * 3 > MaxImageBytes + 2)
            throw new ProviderRequestException("Decision Models images must be at most 4 MiB decoded.");
        try
        {
            if (Convert.FromBase64String(image[(comma + 1)..]).Length is 0 or > MaxImageBytes)
                throw new ProviderRequestException("Decision Models images must be nonempty and at most 4 MiB decoded.");
        }
        catch (FormatException) { throw new ProviderRequestException("Invalid Decision Models image base64."); }
    }

    private static void ValidateCriteria(string model, int count)
    {
        var max = Starts(model, "s1-fast") ? 16 : Starts(model, "s1-vision") ? 26 : MultipleQuestions(model) ? 64 : IsQuyet(model) ? 10 : int.MaxValue;
        if (count < 2 || count > max) throw new ProviderRequestException($"Invalid number of criteria for Decision Models model '{model}'.");
    }

    private static string? ReadRegion(JsonElement scoped)
    {
        if (scoped.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (RequireObject(scoped, Id).EnumerateObject().Any(option => !option.NameEquals("region")))
            throw new ProviderRequestException("Decision Models only supports the region provider option.");
        return scoped.TryGetProperty("region", out var region) ? NormalizeRegion(region) : null;
    }

    private static JsonElement RequireObject(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object ? value
        : throw new ProviderRequestException($"Decision Models {name} options must be an object.");
    private static string NormalizeRegion(JsonElement value) => NormalizeRegion(value.ValueKind == JsonValueKind.String ? value.GetString() : null);
    private static string NormalizeRegion(string? value)
    {
        var region = value?.ToLowerInvariant();
        return region is "global" or "eu" ? region : throw new ProviderRequestException("Decision Models region must be 'global' or 'eu'.");
    }
    private static bool Starts(string model, string prefix) => model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    private static bool MultipleQuestions(string model) => Starts(model, "s1-pro") || Starts(model, "reax-");
    private static bool IsQuyet(string model) => model.Equals("quyet-1-large", StringComparison.OrdinalIgnoreCase);
    private static int? ReadSize(JsonElement item, string name) => Property(item, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var number) ? number : null;

    private sealed record NativeResult(string Model, JsonElement Body, Dictionary<string, string?> Headers, OpenAIDecisionAnswer[] Answers, int Input, int Output);

    private sealed record Question(string Id, OpenAIDecisionQuestion Contract, DecisionBooleanCriteria? Boolean)
    {
        public string Type => Boolean is not null || Contract is OpenAIDecisionPredicateQuestion ? "noul" : Contract.Type;
        public string[] OptionIds { get; } = Contract is OpenAIDecisionChoiceQuestion choice ? MapOptions(choice) : [];

        private static string[] MapOptions(OpenAIDecisionChoiceQuestion question)
        {
            var labels = question.Choices.Select(choice => choice.Value.Value is { ValueKind: JsonValueKind.String } value
                ? value.GetString()! : choice.Value.Value.GetRawText()).ToArray();
            var reserved = labels.ToHashSet(StringComparer.Ordinal);
            var used = new HashSet<string>(StringComparer.Ordinal);
            return labels.Select((label, i) =>
            {
                if (used.Add(label)) return label;
                string id;
                do { id = "option-" + DecisionRequests.Index(i++); } while (reserved.Contains(id) || !used.Add(id));
                return id;
            }).ToArray();
        }
    }
}
