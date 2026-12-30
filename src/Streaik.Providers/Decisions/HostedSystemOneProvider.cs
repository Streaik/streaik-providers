using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionRequests;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers.Decisions;

internal abstract class HostedSystemOneProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : DirectSystemOneProvider(clients, credentials, id)
{
    protected abstract string ModelsPath { get; }
    protected abstract string ModelsField { get; }
    protected abstract Model? DescribeModel(JsonElement row);

    public sealed override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in await ReadCatalogAsync(client, ct))
            if (DescribeModel(row) is { } model && seen.Add(model.Id)) yield return model;
    }

    protected async Task<JsonElement.ArrayEnumerator> ReadCatalogAsync(HttpClient client, CancellationToken ct)
    {
        var root = await NativeHttp.GetAsync<JsonElement>(client, ModelsPath, headers => headers.Accept.ParseAdd("application/json"), ct);
        var rows = Property(root, ModelsField);
        return rows.ValueKind == JsonValueKind.Array ? rows.EnumerateArray() : throw new JsonException("Missing System One model catalog.");
    }

    protected override Task ValidateModelAsync(string model, CancellationToken ct) => Task.CompletedTask;
}

// Direct System One results are independent of whether discovery is static or hosted.
internal abstract class DirectSystemOneProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : SystemOneDecisionProvider(clients, credentials, id)
{
    private static readonly JsonSerializerOptions HostedJson = new(Json) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    protected sealed override bool DirectResult => true;
    protected sealed override JsonSerializerOptions WireJson => HostedJson;
    protected sealed override bool IsNoulOnly(string model) => false;
    protected virtual bool SupportsImages => false;

    internal bool IsTrackingHeader(string name) => AdditionalResponseHeader(name) || name.ToLowerInvariant() is
        "x-request-id" or "x-ratelimit-limit" or "x-ratelimit-remaining" or "x-ratelimit-reset" or "retry-after";

    protected override OpenAIDecisionUsage? MapOpenAIUsage(JsonElement usage, int? input, int? output)
        // The compatibility contract cannot represent partial counts. Native usage and telemetry can.
        => input is { } knownInput && output is { } knownOutput ? new()
        {
            InputTokens = knownInput, OutputTokens = knownOutput, TotalTokens = checked(knownInput + knownOutput),
            InputTokensDetails = null!, OutputTokensDetails = null!
        } : null;

    protected sealed override void MapOpenAIOptions(OpenAIDecisionRequest request, DecisionRequest mapped)
    {
        var options = request.AdditionalProperties is { } extras ? new Dictionary<string, JsonElement>(extras) : new();
        if (request.Input.Items is { } items)
        {
            var images = new List<string>();
            var state = items.Select(item =>
            {
                if (item is not OpenAIDecisionInputMessage message) return JsonSerializer.SerializeToElement(item, Json);
                var content = message.Content.Text;
                if (content is null)
                {
                    var parts = new List<string>();
                    foreach (var part in message.Content.Parts ?? [])
                        switch (part)
                        {
                            case OpenAIDecisionInputText text: parts.Add(text.Text); break;
                            case OpenAIDecisionInputImage image when SupportsImages: images.Add(image.ImageUrl); break;
                            default: throw new ProviderRequestException("This Decision provider does not support this input part.");
                        }
                    content = string.Concat(parts);
                }
                return JsonSerializer.SerializeToElement(message.Phase is { } phase
                    ? (object)new { role = message.Role, content, phase } : new { role = message.Role, content }, WireJson);
            }).ToArray();
            if (images.Count > 0)
            {
                if (options.TryGetValue("images", out var supplied) && supplied.ValueKind != JsonValueKind.Array)
                    throw new ProviderRequestException("Decision images must be an array.");
                var embedded = images.Select(image => JsonSerializer.SerializeToElement(image, Json));
                options["images"] = JsonSerializer.SerializeToElement(supplied.ValueKind == JsonValueKind.Array
                    ? embedded.Concat(supplied.EnumerateArray()) : embedded, Json);
            }
            mapped.State = [new DecisionJsonPart(state is [var single] && String(single, "role") == "user" && String(single, "content") == ""
                && images.Count > 0 ? Property(single, "content") : JsonSerializer.SerializeToElement(state, Json))];
        }
        if (options.Count > 0) mapped.ProviderOptions = new() { [ProviderId] = JsonSerializer.SerializeToElement(options, Json) };
    }

    protected sealed override (JsonElement State, JsonElement Images, JsonElement TextState) MapState(DecisionRequest request)
    {
        var images = new List<JsonElement>();
        var state = new List<JsonElement>();
        foreach (var part in request.State)
        {
            if (part is DecisionJsonPart json) state.Add(json.Value);
            else if (part is DecisionFilePart { Data: not DecisionFileText } file)
            {
                if (!SupportsImages || file.ProviderOptions is { Count: > 0 })
                    throw new ProviderRequestException("This Decision provider does not support this file input.");
                images.Add(JsonSerializer.SerializeToElement(InlineImage(file), Json));
            }
            else state.Add(JsonSerializer.SerializeToElement(PartText(part), Json));
        }
        var value = state.Count switch
        {
            0 => JsonSerializer.SerializeToElement("", Json),
            1 => state[0],
            _ => JsonSerializer.SerializeToElement(state, Json)
        };
        var hasImages = images.Count > 0;
        foreach (var option in Options(request, ProviderId))
        {
            if (SupportsImages && option is { Name: "images", Value.ValueKind: JsonValueKind.Array })
            {
                hasImages = true;
                images.AddRange(option.Value.EnumerateArray());
            }
            else if (!AcceptsOption(option)) throw new ProviderRequestException($"Unsupported decision option '{option.Name}'.");
        }
        return (value, hasImages ? JsonSerializer.SerializeToElement(images, WireJson) : default, value);
    }

    protected virtual bool AcceptsOption(JsonProperty option) => false;

    protected sealed override Dictionary<string, object> BuildQuestions(DecisionRequest request, JsonElement state)
    {
        var limit = ChoiceLimit(request.Model);
        var questions = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, question) in request.Questions)
        {
            if (!ValidQuestionId(name)) throw new ProviderRequestException("Invalid System One question ID.");
            if (RequiresInstructions && (question.Instructions is null || question.Instructions.Value is { ValueKind: JsonValueKind.String } text
                && string.IsNullOrWhiteSpace(text.GetString()))) throw new ProviderRequestException("Each question requires instructions.");
            var item = new Dictionary<string, object?> { ["type"] = question is DecisionBooleanQuestion ? "noul" : question.Type };
            if (question.Instructions is { } instructions) item["instructions"] = instructions.Value;
            switch (question)
            {
                case DecisionChoiceQuestion choice when choice.Criteria.Count >= MinimumChoices && choice.Criteria.Count <= limit
                    && choice.Criteria.Keys.All(key => !string.IsNullOrWhiteSpace(key) && key.Length <= ChoiceNameLimit):
                    item["criteria"] = choice.Criteria;
                    break;
                case DecisionScoreQuestion score when score.Criteria.Count >= MinimumScoreLevels && score.Criteria.Count <= MaximumScoreLevels:
                    item["criteria"] = score.Criteria;
                    break;
                case DecisionBooleanQuestion boolean:
                    if (boolean.Criteria is { } criteria) item["criteria"] = criteria;
                    break;
                case DecisionBoxQuestion when SupportsBox: break;
                default: throw new ProviderRequestException($"Choice requires {MinimumChoices}–{limit} named options and Score requires {MinimumScoreLevels}–{MaximumScoreLevels} ordered levels.");
            }
            questions.Add(name, item);
        }
        return questions;
    }

    protected virtual int ChoiceNameLimit => int.MaxValue;
    protected virtual int MinimumScoreLevels => 2;
    protected virtual int MaximumScoreLevels => 10;
}
