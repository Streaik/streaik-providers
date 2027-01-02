using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class HumeAIProvider
{
    private const string DecisionsEndpoint = "https://api.cloud.hume.ai/v0/decisions/file";
    private const int MaxDecisionBody = 25_000_000;

    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("HumeAI Audio Decisions requires audio file input, which OpenAI decision requests cannot carry.", 422);

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!request.Model.Equals(AudioDecisions, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Use the audio-decisions model for HumeAI decisions.");
        var options = new JsonObject();
        foreach (var option in DecisionRequests.Options(request, Id)) options[option.Name] = JsonNode.Parse(option.Value.GetRawText());
        var native = options["questions"] as JsonObject;
        if (options.ContainsKey("questions") && native is null) throw new ProviderRequestException("HumeAI questions must be an object.");
        options.Remove("questions");
        DecisionRequests.Validate(request, hasNativeQuestions: native is { Count: > 0 }, supportsBox: false);

        var questions = new JsonObject();
        foreach (var (id, question) in request.Questions) questions[id] = Question(id, question);
        if (native is not null)
            foreach (var (id, question) in native)
            {
                if (questions.ContainsKey(id)) throw new ProviderRequestException($"HumeAI question '{id}' is defined twice.");
                questions[id] = question?.DeepClone();
            }

        var context = new List<string>();
        var files = new List<(string Name, string FileName, string MediaType, byte[] Data)>();
        foreach (var part in request.State)
        {
            if (part is DecisionFilePart { Data: DecisionFileBytes bytes } file && file.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            {
                var name = FileName(file);
                if (files.Any(item => item.Name == name)) throw new ProviderRequestException("HumeAI audio part names must be unique.");
                try { files.Add((name, file.Filename ?? name, file.MediaType, Convert.FromBase64String(bytes.Data))); }
                catch (FormatException) { throw new ProviderRequestException("HumeAI audio must be base64 encoded."); }
            }
            else if (part is DecisionFilePart { Data: not DecisionFileText })
                throw new ProviderRequestException("HumeAI Audio Decisions accepts inline audio files, text, and JSON state parts.");
            else context.Add(DecisionRequests.PartText(part));
        }
        if (files.Count is < 1 or > 8) throw new ProviderRequestException("HumeAI Audio Decisions requires one to eight audio files.");

        var body = new JsonObject();
        foreach (var (name, value) in options) body[name] = value?.DeepClone();
        if (body["context"] is JsonValue existing && existing.TryGetValue<string>(out var configured)) context.Add(configured);
        if (context.Count > 0) body["context"] = string.Join("\n", context);
        body["questions"] = questions;

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(body.ToJsonString(Json), Encoding.UTF8, "application/json"), "request");
        foreach (var (name, fileName, mediaType, data) in files)
        {
            var content = new ByteArrayContent(data);
            try { content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType); }
            catch (FormatException) { throw new ProviderRequestException("Invalid HumeAI audio media type."); }
            if (files.Count == 1) form.Add(content, "file", fileName);
            else form.Add(content, name, fileName);
        }
        if (files.Sum(item => (long)item.Data.Length) > MaxDecisionBody) throw new ProviderRequestException("HumeAI request bodies are limited to 25,000,000 bytes.", 413);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, DecisionsEndpoint) { Content = form };
        Auth(key)(message.Headers);
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct, errorCode: error => DecisionResults.String(error, "code"));
        var result = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);

        var answers = DecisionResults.Property(result, "answers");
        if (answers.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid HumeAI decision answers.");
        var mapped = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
        foreach (var (id, question) in request.Questions) mapped[id] = Answer(question, DecisionResults.Property(answers, id));
        var input = DecisionResults.Integer(DecisionResults.Property(result, "received"), "input_tokens");
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(response).ToDictionary(item => item.Key, item => (string?)item.Value);
        return new() { Answers = mapped, Usage = new() { InputTokens = input, OutputTokens = 0 }, Warnings = [],
            ProviderMetadata = NativeMediaOptions.Metadata(Id, result),
            Response = new() { Id = DecisionResults.String(result, "run_id"), ModelId = request.Model, Timestamp = DateTimeOffset.UtcNow,
                Headers = responseHeaders, Body = result } };
    }

    private static string FileName(DecisionFilePart file)
    {
        var name = file.ProviderOptions?.GetValueOrDefault(Id) is { ValueKind: JsonValueKind.Object } options
            && options.TryGetProperty("name", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()
            : Path.GetFileNameWithoutExtension(file.Filename);
        if (string.IsNullOrWhiteSpace(name) || name.Any(c => char.IsControl(c) || c is '{' or '}' or '"'))
            return "file";
        return name;
    }

    private static JsonObject Question(string id, DecisionQuestion question)
    {
        var node = new JsonObject
        {
            ["type"] = question is DecisionBooleanQuestion ? "noul" : question.Type,
            ["instructions"] = Text(question.Instructions, id)
        };
        switch (question)
        {
            case DecisionBooleanQuestion { Criteria: { } criteria }:
                var guidance = new JsonObject();
                if (criteria.True is { } yes) guidance["true"] = Text(yes, id);
                if (criteria.False is { } no) guidance["false"] = Text(no, id);
                if (guidance.Count > 0) node["criteria"] = guidance;
                break;
            case DecisionChoiceQuestion choice:
                node["criteria"] = new JsonArray(choice.Criteria.Select(option =>
                {
                    var item = new JsonObject { ["name"] = option.Key };
                    if (option.Value is { } description) item["description"] = Text(description, id);
                    return (JsonNode)item;
                }).ToArray());
                break;
            case DecisionScoreQuestion score:
                node["criteria"] = new JsonArray(score.Criteria.Select(level => (JsonNode)JsonValue.Create(Text(level, id))!).ToArray());
                break;
            case DecisionBooleanQuestion: break;
            default: throw new ProviderRequestException($"HumeAI does not support the question type of '{id}'.");
        }
        return node;
    }

    private static string Text(DecisionInput? input, string id) => input?.Value is { ValueKind: JsonValueKind.String } value && value.GetString() is { Length: > 0 } text
        ? text : throw new ProviderRequestException($"HumeAI question '{id}' requires nonempty text instructions and criteria.");

    private static DecisionAnswer Answer(DecisionQuestion question, JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object) throw new JsonException("HumeAI did not answer every question.");
        var type = DecisionResults.String(answer, "type");
        switch (question)
        {
            case DecisionBooleanQuestion when type == "noul":
                return new DecisionBooleanAnswer { Probability = DecisionResults.Probability(DecisionResults.Property(answer, "noul")) };
            case DecisionChoiceQuestion choice when type == "choice":
                var options = Distribution(DecisionResults.Property(answer, "probabilities"), choice.Criteria.Keys);
                return DecisionResults.String(answer, "choice") is { } selected && options.ContainsKey(selected)
                    ? new DecisionChoiceAnswer { Choice = selected, Probabilities = options }
                    : throw new JsonException("HumeAI returned an unknown choice.");
            case DecisionScoreQuestion score when type == "score":
                var levels = Distribution(DecisionResults.Property(answer, "probabilities"), Enumerable.Range(0, score.Criteria.Count()).Select(DecisionRequests.Index));
                var value = DecisionResults.Number(DecisionResults.Property(answer, "score"));
                return value >= 0 && value <= levels.Count - 1
                    ? new DecisionScoreAnswer { Score = value, Probabilities = levels }
                    : throw new JsonException("HumeAI returned an invalid score.");
            default: throw new JsonException("HumeAI returned an unexpected decision answer type.");
        }
    }

    // Hume rounds each probability, so the sum can drift by half a unit of the last digit per entry.
    private static Dictionary<string, double> Distribution(JsonElement value, IEnumerable<string> keys)
    {
        var expected = keys.ToHashSet(StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid HumeAI decision distribution.");
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!expected.Contains(field.Name) || !result.TryAdd(field.Name, DecisionResults.Probability(field.Value)))
                throw new JsonException("Invalid HumeAI decision distribution key.");
        if (result.Count != expected.Count || Math.Abs(result.Values.Sum() - 1) > expected.Count * 0.00005 + 1e-6)
            throw new JsonException("Invalid HumeAI decision distribution sum.");
        return result;
    }
}
