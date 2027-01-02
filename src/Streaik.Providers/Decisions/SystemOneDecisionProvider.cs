using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Streaik.Catalog;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;
using static Streaik.Providers.Decisions.DecisionRequests;

namespace Streaik.Providers.Decisions;

// These providers have independent credentials and catalogs, but share the System One wire format.
internal abstract class SystemOneDecisionProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : IModelListingProvider, IDecisionsProvider
{
    private const string Tev = "togethercomputer/tev1-4b-experimental";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> Models = new(StringComparer.Ordinal);
    protected virtual int ChoiceLimit(string model) => model == Tev ? 20 : 255;
    protected virtual bool IsNoulOnly(string model) => IsSpan(model);
    protected virtual bool UsesTextNoulCriteria(string model) => model == Tev;
    protected virtual JsonSerializerOptions WireJson => Json;
    protected virtual int QuestionLimit => 8;
    protected virtual int MinimumChoices => 2;
    protected virtual bool RequiresInstructions => true;
    protected virtual bool SupportsBox => false;
    protected virtual bool DirectResult => false;
    protected virtual string DecisionPath => "v1/systemone";
    protected string ProviderId => id;
    protected HttpClient CreateClient() => clients.CreateClient(id);
    protected string GetRequiredApiKey() => MediaHttp.RequiredKey(credentials, id);

    public virtual IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(id, credentials.GetApiKey(id), ct);

    internal static bool IsSpan(string model) => model is "respan/span-01" or "respan/span-01-lite";

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await SendAsync(request, headers, ct);
        return new() { Answers = result.Answers, Usage = result.Usage,
            ProviderMetadata = Metadata(result), Response = new() { Body = result.Body, ModelId = $"{id}/{result.Model}",
                Id = ResponseId(result.Body, result.Headers),
                Timestamp = DateTimeOffset.UtcNow, Headers = result.Headers } };
    }

    protected virtual string? ResponseId(JsonElement body, Dictionary<string, string?> headers)
        => DirectResult ? String(body, "id") ?? headers.GetValueOrDefault("Inference-Id")
            : String(Property(body, "data"), "requestId") ?? headers.GetValueOrDefault("x-request-id");

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await DecideWithMetadataAsync(request, headers, ct)).Response;

    internal async Task<(OpenAIDecisionResponse Response, DecisionUsage? Usage, Dictionary<string, string?> Headers)> DecideWithMetadataAsync(
        OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        Validate(request);
        if (request is { SafetyIdentifier: not null } or { PromptCacheKey: not null } or { PromptCacheOptions: not null })
            throw new ProviderRequestException("Decision API does not support these OpenAI decision options.");
        var input = JsonSerializer.SerializeToElement(request.Input, Json);
        if (IsNoulOnly(request.Model) && input.ValueKind == JsonValueKind.Array) input = SpanFromOpenAI(input);
        else input = MapOpenAIState(input);
        var mapped = new DecisionRequest { Model = request.Model, State = [new DecisionJsonPart(input)] };
        MapOpenAIOptions(request, mapped);
        var ids = new List<string>();
        var reserved = request.Questions.Select(question => question.Name).OfType<string>().Where(ValidQuestionId).ToHashSet(StringComparer.Ordinal);
        var next = 0;
        foreach (var question in request.Questions)
        {
            var id = question.Name;
            if (id is null || !ValidQuestionId(id) || mapped.Questions.ContainsKey(id))
            {
                do { id = $"question-{Index(next++)}"; } while (!reserved.Add(id));
            }
            ids.Add(id);
            DecisionQuestion translated = question switch
            {
                OpenAIDecisionPredicateQuestion => new DecisionBooleanQuestion(),
                OpenAIDecisionChoiceQuestion choice => new DecisionChoiceQuestion { Criteria = choice.Choices.Select((item, index) =>
                    KeyValuePair.Create<string, DecisionInput?>($"option-{Index(index)}", new(ChoiceDescription(item.Value, item.Description)))).ToDictionary() },
                OpenAIDecisionScoreQuestion score => new DecisionScoreQuestion { Criteria = score.Levels.Select(level =>
                    (DecisionInput?)new DecisionInput(Describe(level.Label, level.Description))).ToArray() },
                _ => throw new ProviderRequestException("Unsupported Decision API question.")
            };
            translated.Instructions = new DecisionInput(TextContent(JsonSerializer.SerializeToElement(question.InstructionContent, Json)));
            mapped.Questions.Add(id, translated);
        }
        var result = await SendAsync(mapped, headers, ct);
        var nativeResult = ResultBody(result.Body);
        var native = Property(nativeResult, "answers");
        var usage = Property(nativeResult, "usage");
        var nativeUsage = MapOpenAIUsage(usage, result.Input, result.Output);
        return (new() { Model = result.Model, Usage = nativeUsage!, Answers = request.Questions.Select((question, i) =>
                OpenAIAnswer(question, result.Answers[ids[i]], Property(native, ids[i]))).ToArray(),
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(result), Json) } }, result.Usage, result.Headers);
    }

    protected virtual OpenAIDecisionUsage? MapOpenAIUsage(JsonElement usage, int? input, int? output)
    {
        var nativeUsage = usage.ValueKind == JsonValueKind.Object ? usage.Deserialize<OpenAIDecisionUsage>(Json) : null;
        if (nativeUsage is not null && !usage.TryGetProperty("total_tokens", out _))
            nativeUsage.TotalTokens = checked(nativeUsage.InputTokens + nativeUsage.OutputTokens);
        if (DirectResult && nativeUsage is not null)
        {
            if (input is null || output is null) nativeUsage = null;
            else
            {
                if (!usage.TryGetProperty("input_tokens_details", out _)) nativeUsage.InputTokensDetails = null!;
                if (!usage.TryGetProperty("output_tokens_details", out _)) nativeUsage.OutputTokensDetails = null!;
            }
        }
        return nativeUsage;
    }

    private Dictionary<string, JsonElement> Metadata(Reply result)
        => ReportedProviderCost.Attach(new() { [id] = result.Body }, result.Cost)!;

    protected virtual bool ValidQuestionId(string value) => ValidId(value);
    protected virtual JsonElement MapOpenAIState(JsonElement input) => input;

    protected virtual void MapOpenAIOptions(OpenAIDecisionRequest request, DecisionRequest mapped)
    {
        if (request.AdditionalProperties?.Count > 0)
            throw new ProviderRequestException("Decision API does not support additional OpenAI decision options.");
    }

    protected virtual (JsonElement State, JsonElement Images, JsonElement TextState) MapState(DecisionRequest request)
    {
        if (Options(request, id).Any()) throw new ProviderRequestException("Decision API does not support additional request options.");
        var state = request.State is [DecisionJsonPart json] ? json.Value
            : JsonSerializer.SerializeToElement(string.Join("\n", request.State.Select(part => PartText(part))), Json);
        return (state, default, state);
    }

    protected virtual bool HasNativeQuestions(DecisionRequest request) => false;

    private async Task<Reply> SendAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        Validate(request, requiresInstructions: RequiresInstructions, supportsBox: SupportsBox, hasNativeQuestions: HasNativeQuestions(request));
        await ValidateModelAsync(request.Model, ct);
        if (request.Questions.Count > QuestionLimit) throw new ProviderRequestException($"Decision API accepts at most {QuestionLimit} questions.");

        var (state, images, textState) = MapState(request);
        var questions = BuildQuestions(request, state);
        var payload = BuildPayload(request, state, images, textState, questions);
        var outbound = DirectResult && !ForwardDirectHeaders ? new(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        if (!DirectResult && outbound.TryGetValue("Idempotency-Key", out var idempotency))
        {
            if (idempotency.Length is < 8 or > 64 || !idempotency.All(IdCharacter))
                throw new ProviderRequestException("Decision API Idempotency-Key must contain 8–64 letters, digits, underscores or hyphens.");
        }
        else if (!DirectResult) outbound["Idempotency-Key"] = Guid.NewGuid().ToString("N");

        var key = GetRequiredApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await PostDecisionAsync(request, client, payload, key, outbound, ct);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var safeHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        foreach (var header in upstream)
            if (header.Value is { Length: > 0 } && AdditionalResponseHeader(header.Key)) safeHeaders[header.Key] = header.Value;
        safeHeaders = safeHeaders.Where(header => header.Value?.Contains(key, StringComparison.Ordinal) != true)
            .ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase);
        if (!DirectResult)
        {
            var code = Property(raw, "code");
            if (code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var status)) throw new JsonException("Decision API returned no status code.");
            if (status != 0) throw new UpstreamHttpException(HttpStatusCode.BadGateway,
                ProviderErrorText.Sanitize(String(safe, "message"), [key]) ?? "Decision API rejected the request.")
                { NativeCode = status.ToString(CultureInfo.InvariantCulture), RetryAfter = safeHeaders.GetValueOrDefault("Retry-After") };
        }
        var result = ResultBody(safe);
        var native = Property(result, "answers");
        if (native.ValueKind != JsonValueKind.Object || native.EnumerateObject().Count() != questions.Count)
            throw new JsonException("Decision API must answer each question exactly once.");
        var answers = request.Questions.ToDictionary(item => item.Key, item => ReadAnswer(item.Value, Property(native, item.Key)), StringComparer.Ordinal);
        var usage = Property(result, "usage");
        var input = TokenCount(usage, "input_tokens");
        var output = TokenCount(usage, "output_tokens");
        if ((long)(input ?? 0) + (output ?? 0) > int.MaxValue) throw new JsonException("Invalid Decision API token total.");
        var model = ResolveResponseModel(result, request.Model);
        return new(model, safe, safeHeaders, answers, input, output, ResponseCost(safe, safeHeaders) ?? await DecisionCostAsync(client, model, usage, ct));
    }

    protected virtual decimal? ResponseCost(JsonElement body, Dictionary<string, string?> headers) => HeaderCost(headers);
    protected virtual decimal? HeaderCost(Dictionary<string, string?> headers) => null;
    protected virtual string ChoiceDescription(OpenAIDecisionChoiceValue value, string? description) => Describe(value.Value.ToString(), description);
    protected virtual bool ForwardDirectHeaders => false;
    protected virtual string ResolveResponseModel(JsonElement result, string requestedModel) => RequiredModel(result);
    protected virtual bool AdditionalResponseHeader(string name) => DirectResult && name.Equals("Inference-Id", StringComparison.OrdinalIgnoreCase);

    protected virtual Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(DecisionRequest request,
        HttpClient client, JsonElement payload, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => PostDecisionAsync(client, payload, key, headers, ct);

    protected virtual Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(HttpClient client, JsonElement payload,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => NativeHttp.PostJsonAsync(client, DecisionPath, payload, NativeHttp.Bearer(key), headers, WireJson, ct,
            errorText: body => String(body, "message"), errorCode: ErrorCode);

    protected virtual Task<decimal?> DecisionCostAsync(HttpClient client, string model, JsonElement usage, CancellationToken ct)
        => Task.FromResult<decimal?>(null);

    protected virtual JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
        Dictionary<string, object> questions) => BuildPayload(request.Model, state, images, textState, questions);

    protected virtual Dictionary<string, object> BuildQuestions(DecisionRequest request, JsonElement state)
    {
        var span = IsNoulOnly(request.Model);
        if (state.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(state.GetString()))
            throw new ProviderRequestException("Decision API requires non-empty text state.");
        if (span && state.ValueKind != JsonValueKind.String && !ValidSpanConversation(state))
            throw new ProviderRequestException("Span requires text or a conversation with input messages and an assistant output.");

        var questions = new Dictionary<string, object>(StringComparer.Ordinal);
        var limit = ChoiceLimit(request.Model);
        foreach (var (questionId, question) in request.Questions)
        {
            if (!ValidId(questionId)) throw new ProviderRequestException("Decision API question IDs must start with an ASCII letter and contain at most 64 letters, digits, underscores or hyphens.");
            if (span && question is not DecisionBooleanQuestion) throw new ProviderRequestException("Span supports Noul questions only.");
            var instructions = RequireText(question.Instructions, "Decision API instructions");
            questions.Add(questionId, question switch
            {
                DecisionBooleanQuestion { Criteria: null } => new { type = "noul", instructions },
                DecisionBooleanQuestion boolean => new { type = "noul", instructions, criteria = Noul(boolean.Criteria!, UsesTextNoulCriteria(request.Model)) },
                DecisionChoiceQuestion choice when choice.Criteria.Count >= MinimumChoices && choice.Criteria.Count <= limit
                    && choice.Criteria.Keys.All(name => !string.IsNullOrWhiteSpace(name)) => new { type = "choice", instructions,
                        criteria = choice.Criteria.ToDictionary(item => item.Key, item => item.Value is null ? item.Key : RequireText(item.Value, "Choice descriptions")) },
                DecisionChoiceQuestion => throw new ProviderRequestException($"Decision API Choice requires {MinimumChoices}–{limit} named options for this model."),
                DecisionScoreQuestion score when score.Criteria.Count is >= 2 and <= 10 => new { type = "score", instructions,
                    criteria = score.Criteria.Select(item => RequireText(item, "Score levels")).ToArray() },
                _ => throw new ProviderRequestException("Decision API Score requires 2–10 ordered strings.")
            });
        }

        return questions;
    }

    private JsonElement ResultBody(JsonElement raw) => DirectResult ? raw : Property(Property(raw, "data"), "result");

    protected virtual Task ValidateModelAsync(string model, CancellationToken ct)
    {
        var models = Models.GetOrAdd(id, provider => (ProviderCatalog.ReadModels(provider)?.Deserialize<ModelResponse>(Json)
            ?? throw new InvalidOperationException("Missing Decision API catalog.")).Data.Select(item => item.Id[(provider.Length + 1)..]).ToHashSet(StringComparer.Ordinal));
        if (model != "jev-latest" && !models.Contains(model)) throw new ProviderRequestException("Unknown Decision API model.", 404);
        return Task.CompletedTask;
    }

    protected virtual JsonElement BuildPayload(string model, JsonElement state, JsonElement images, JsonElement textState, Dictionary<string, object> questions)
    {
        var payload = JsonSerializer.SerializeToElement(new { model, state, questions }, Json);
        if (Encoding.UTF8.GetByteCount(payload.GetRawText()) > 32 * 1024)
            throw new ProviderRequestException("Decision API requests are limited to 32 KiB.", 413);
        return payload;
    }

    private static int? TokenCount(JsonElement usage, string name) => Property(usage, name).ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
        ? null : Integer(usage, name);

    private static string? ErrorCode(JsonElement raw) => Property(raw, "code") is { ValueKind: JsonValueKind.Number } code
        && code.TryGetInt32(out var value) ? value.ToString(CultureInfo.InvariantCulture) : String(raw, "code");

    private static Dictionary<string, JsonElement> Noul(DecisionBooleanCriteria criteria, bool requiresText)
    {
        var fields = JsonSerializer.SerializeToElement(criteria, Json).EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        if (requiresText && fields.Values.Any(value => value.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("This model requires text for supplied Noul criteria.");
        return fields;
    }

    private static bool ValidId(string id) => id.Length is >= 1 and <= 64 && char.IsAsciiLetter(id[0]) && id.All(IdCharacter);
    private static bool IdCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-';
    private static string Describe(string label, string? description) => string.IsNullOrWhiteSpace(description) ? label : $"{label}: {description}";
    private static string RequireText(DecisionInput? input, string name) => input?.Value is { ValueKind: JsonValueKind.String } text
        && !string.IsNullOrWhiteSpace(text.GetString()) ? text.GetString()! : throw new ProviderRequestException($"{name} must be non-empty text.");

    private static string TextContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString()!;
        if (content.ValueKind == JsonValueKind.Array && content.EnumerateArray().All(part => String(part, "type") == "input_text" && String(part, "text") is not null))
            return string.Concat(content.EnumerateArray().Select(part => String(part, "text")));
        throw new ProviderRequestException("Decision API requires text content in this field.");
    }

    private static JsonElement SpanFromOpenAI(JsonElement input)
    {
        if (input.GetArrayLength() == 1 && String(input[0], "role") == "user")
            return JsonSerializer.SerializeToElement(TextContent(Property(input[0], "content")), Json);
        var messages = input.EnumerateArray().Select(item => new { role = String(item, "role"), content = TextContent(Property(item, "content")) }).ToArray();
        if (messages.Length < 2) throw new ProviderRequestException("Span conversations require input and an assistant output.");
        return JsonSerializer.SerializeToElement(new { input = messages[..^1], output = messages[^1] }, Json);
    }

    private static bool ValidSpanConversation(JsonElement state) => state.ValueKind == JsonValueKind.Object && state.EnumerateObject().Count() == 2
        && Property(state, "input") is { ValueKind: JsonValueKind.Array } input && input.GetArrayLength() > 0
        && input.EnumerateArray().All(message => Message(message, output: false)) && Message(Property(state, "output"), output: true);

    private static bool Message(JsonElement item, bool output) => item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Count() == 2
        && !string.IsNullOrWhiteSpace(String(item, "content")) && (output ? String(item, "role") == "assistant"
            : String(item, "role") is "system" or "user" or "assistant" or "tool");

    protected virtual DecisionAnswer ReadAnswer(DecisionQuestion question, JsonElement answer)
    {
        var expected = question is DecisionBooleanQuestion ? "noul" : question.Type;
        if (String(answer, "type") != expected) throw new JsonException("Decision API answer type does not match the question.");
        var probabilities = Property(answer, "probabilities");
        if (question is DecisionBooleanQuestion) return new DecisionBooleanAnswer { Probability = ReadNoul(answer) };
        if (DirectResult && question is DecisionScoreQuestion directScore && probabilities.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            && Number(Property(answer, "score")) is var directLevel && directLevel >= 0 && directLevel <= directScore.Criteria.Count - 1)
            return new DecisionScoreAnswer { Score = directLevel };
        if (probabilities.ValueKind != JsonValueKind.Object) throw new JsonException("Decision API returned no probability map.");
        var entries = probabilities.EnumerateObject().Select(pair => (pair.Name, Probability(pair.Value)));
        if (question is DecisionChoiceQuestion choice && String(answer, "choice") is { } selected && choice.Criteria.ContainsKey(selected))
            return new DecisionChoiceAnswer { Choice = selected, Probabilities = Distribution(entries, choice.Criteria.Keys) };
        if (question is DecisionScoreQuestion score && Number(Property(answer, "score")) is var level && level >= 0 && level <= score.Criteria.Count - 1)
            return new DecisionScoreAnswer { Score = level, Probabilities = Distribution(entries, Enumerable.Range(0, score.Criteria.Count).Select(Index)) };
        throw new JsonException("Decision API returned an invalid choice or score.");
    }

    protected virtual double ReadNoul(JsonElement answer) => Probability(Property(answer, "noul"));

    private static OpenAIDecisionAnswer OpenAIAnswer(OpenAIDecisionQuestion question, DecisionAnswer value, JsonElement native)
    {
        var confidence = Property(native, "confidence");
        double Confidence(double fallback) => confidence.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? fallback : Probability(confidence);
        return (question, value) switch
        {
            (_, DecisionRefusalAnswer) => new OpenAIDecisionRefusalAnswer { Name = question.Name },
            (OpenAIDecisionPredicateQuestion, DecisionBooleanAnswer answer) => new OpenAIDecisionPredicateAnswer { Name = question.Name, Probability = answer.Probability },
            (OpenAIDecisionChoiceQuestion choice, DecisionChoiceAnswer { Probabilities: { } probabilities } answer) => new OpenAIDecisionChoiceAnswer
            { Name = question.Name, Choice = choice.Choices[int.Parse(answer.Choice.AsSpan("option-".Length), CultureInfo.InvariantCulture)].Value,
                Confidence = Confidence(probabilities[answer.Choice]), Probabilities = choice.Choices.Select((item, i) => new OpenAIDecisionChoiceProbability
                    { Value = item.Value, Probability = probabilities[$"option-{Index(i)}"] }).ToArray() },
            (OpenAIDecisionScoreQuestion score, DecisionScoreAnswer { Probabilities: { } probabilities } answer) => new OpenAIDecisionScoreAnswer
            { Name = question.Name, Score = answer.Score, Confidence = Confidence(probabilities.Values.Max()),
                Probabilities = score.Levels.Select((item, i) => new OpenAIDecisionScoreProbability
                    { Label = item.Label, Value = i, Probability = probabilities[Index(i)] }).ToArray() },
            (OpenAIDecisionScoreQuestion, DecisionScoreAnswer answer) when confidence.ValueKind == JsonValueKind.Number
                => new OpenAIDecisionScoreAnswer { Name = question.Name, Score = answer.Score, Confidence = Probability(confidence) },
            _ => throw new JsonException("Invalid Decision API answer.")
        };
    }

    private sealed record Reply(string Model, JsonElement Body, Dictionary<string, string?> Headers,
        Dictionary<string, DecisionAnswer> Answers, int? Input, int? Output, decimal? Cost)
    {
        internal DecisionUsage? Usage => Input is null && Output is null ? null : new() { InputTokens = Input, OutputTokens = Output };
    }
}
