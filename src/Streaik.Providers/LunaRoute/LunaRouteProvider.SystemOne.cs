using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class LunaRouteProvider
{
    internal DirectSystemOneProvider DecisionAdapter { get; } = new SystemOne(clients, credentials);

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);
    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);

    private sealed class SystemOne(IHttpClientFactory clients, IProviderCredentials credentials) : DirectSystemOneProvider(clients, credentials, Id)
    {
        protected override bool SupportsImages => true;
        protected override bool ForwardDirectHeaders => true;
        protected override int QuestionLimit => int.MaxValue; // Per-model limits are enforced upstream.
        protected override int MinimumChoices => 1;
        protected override int MinimumScoreLevels => 1;
        protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
        protected override Task ValidateModelAsync(string model, CancellationToken ct) => Task.CompletedTask;
        protected override bool AcceptsOption(JsonProperty option) => option is { Name: "questions", Value.ValueKind: JsonValueKind.Object };
        protected override bool HasNativeQuestions(DecisionRequest request)
            => DecisionRequests.Options(request, Id).Any(p => AcceptsOption(p) && p.Value.EnumerateObject().Any());

        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
            Dictionary<string, object> questions)
        {
            // Locate has no V4 question variant. Preserve native spans verbatim in provider metadata, including mixed batches.
            foreach (var group in DecisionRequests.Options(request, Id).Where(p => p.Name == "questions"))
                foreach (var q in group.Value.EnumerateObject())
                {
                    if (!ValidQuestionId(q.Name) || String(q.Value, "type") != "locate" || !questions.TryAdd(q.Name, q.Value)
                        || q.Value.EnumerateObject().Any(p => p.Name is not ("type" or "instructions"))
                        || Property(q.Value, "instructions").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String)
                        || state.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(state.GetString()) || images.ValueKind != JsonValueKind.Undefined)
                        throw new ProviderRequestException("Locate requires unique names, text state, optional text instructions, no criteria and no images.");
                }
            if (images.ValueKind == JsonValueKind.Array && images.GetArrayLength() > 1)
                throw new ProviderRequestException("System One accepts at most one state image.");
            return images.ValueKind == JsonValueKind.Undefined
                ? JsonSerializer.SerializeToElement(new { model = request.Model, state, questions }, WireJson)
                : JsonSerializer.SerializeToElement(new { model = request.Model, state, questions, images }, WireJson);
        }

        protected override async Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(HttpClient client,
            JsonElement payload, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            var result = await NativeHttp.PostJsonAsync(client, "systemone", payload, NativeHttp.Bearer(key), headers, WireJson, ct, errorCode: LunaRouteProvider.ErrorCode);
            foreach (var q in payload.GetProperty("questions").EnumerateObject())
            {
                var answer = Property(Property(result.Body, "answers"), q.Name);
                if (String(answer, "type") != String(q.Value, "type") || String(answer, "type") == "locate" && Property(answer, "spans").ValueKind != JsonValueKind.Array)
                    throw new JsonException("Missing or mismatched System One answer.");
            }
            return result;
        }
    }

    internal async Task<ExtractionResponse> ExtractAsync(string model, ExtractionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Fields.Count is < 1 or > 64 || request.MaxOutputTokens != null || request.Reasoning != null || request.ReferenceDate != null)
            throw new ProviderRequestException("System One requires 1–64 fields without generation settings or referenceDate.");
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string> { "model", "state", "fields" });
        if (body.Keys.Any(k => k is not ("images" or "documents" or "options"))) throw new ProviderRequestException("Unsupported System One extraction option.");
        var state = new List<JsonElement>();
        var images = Attachments("images");
        var documents = Attachments("documents");
        foreach (var part in request.State)
            switch (part)
            {
                case DecisionTextPart text: state.Add(JsonSerializer.SerializeToElement(text.Text)); break;
                case DecisionJsonPart json: state.Add(json.Value); break;
                case DecisionFilePart { MediaType: "application/pdf", Data: DecisionFileBytes pdf }:
                    documents.Add(JsonSerializer.SerializeToElement(new { content_type = "application/pdf", base64 = pdf.Data })); break;
                case DecisionFilePart { MediaType: "image/jpeg" or "image/png" or "image/webp", Data: DecisionFileBytes bytes } file:
                    images.Add(JsonSerializer.SerializeToElement($"data:{file.MediaType};base64,{bytes.Data}")); break;
                default: throw new ProviderRequestException("System One extraction accepts text, JSON and inline PDF or image bytes.");
            }
        if (images.Count + documents.Count > 4) throw new ProviderRequestException("System One extraction accepts at most four attachments.");
        if (images.Count > 0) NativeMediaOptions.Set(body, "images", images);
        if (documents.Count > 0) NativeMediaOptions.Set(body, "documents", documents);
        NativeMediaOptions.Set(body, "model", model);
        body["state"] = state.Count == 1 ? state[0] : JsonSerializer.SerializeToElement(state);
        NativeMediaOptions.Set(body, "fields", request.Fields);
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "systemone", body, ChatAuth(), headers, Json, ct, errorCode: ErrorCode);
        var safe = NativeMediaOptions.SafeResult(raw, ApiKey());
        var truncated = Property(safe, "truncated").ValueKind == JsonValueKind.True;
        var answers = new Dictionary<string, ExtractionAnswer>(StringComparer.Ordinal);
        foreach (var item in safe.GetProperty("answers").EnumerateObject())
        {
            if (!request.Fields.TryGetValue(item.Name, out var field) || String(item.Value, "type") != field.Type)
                throw new JsonException("Unexpected System One extraction answer.");
            var typed = new Dictionary<string, JsonElement> { ["type"] = item.Value.GetProperty("type"), ["value"] = item.Value.GetProperty("value") };
            if (item.Value.TryGetProperty("confidence", out var confidence)) typed["confidence"] = confidence;
            if (item.Value.TryGetProperty("p_null", out var pNull)) typed["pNull"] = pNull;
            answers.Add(item.Name, JsonSerializer.SerializeToElement(typed, Json).Deserialize<ExtractionAnswer>(Json) ?? throw new JsonException());
        }
        if (!truncated && answers.Count != request.Fields.Count) throw new JsonException("Missing System One extraction answer.");
        var (input, output) = DecisionResults.Usage(safe);
        return new() { Answers = answers, Usage = new() { InputTokens = input, OutputTokens = output },
            Warnings = truncated ? [new() { Type = "other", Message = "System One extraction was truncated." }] : [],
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe), Response = new() { Body = safe, ModelId = request.Model,
                Timestamp = DateTimeOffset.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) } };

        List<JsonElement> Attachments(string name) => !body.Remove(name, out var items) ? [] : items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().ToList() : throw new ProviderRequestException($"{name} must be an array.");
    }
}
