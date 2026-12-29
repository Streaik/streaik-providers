using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class HopscotchLabsProvider : IDecisionsProvider
{
    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await DecisionsAsync(request, headers, ct)).Result;

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var native = DecisionRequests.ToOpenAI(request, Id, out _);
        var (result, raw, upstream) = await DecisionsAsync(native, headers, ct);
        var answers = request.Questions.Zip(result.Answers).ToDictionary(x => x.First.Key,
            x => OpenAICompatibleDecisions.MapAnswer(x.First.Value, x.Second), StringComparer.Ordinal);
        var sdk = DecisionResults.Sdk(Id, result.Model, raw, upstream, answers, result.Usage.InputTokens, result.Usage.OutputTokens);
        sdk.ProviderMetadata = result.AdditionalProperties!["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>();
        return sdk;
    }

    private async Task<(OpenAIDecisionResponse Result, JsonElement Raw, Dictionary<string, string?> Headers)> DecisionsAsync(
        OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.Input.Text is null) throw new ProviderRequestException("Hopscotch Decisions accepts text input only.", 422);
        if (request.SafetyIdentifier is { } safety && (string.IsNullOrWhiteSpace(safety) || safety.Length > 128)
            || request.Model.StartsWith("eachlabs/", StringComparison.Ordinal) && request.SafetyIdentifier is null)
            throw new ProviderRequestException("Supply a nonblank safety_identifier of at most 128 characters for EachLabs.");
        using var client = CreateClient();
        using var message = NativeHttp.Post("decisions", request, ChatAuth(), headers, DecisionRequests.Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, message, ct, errorCode: ErrorCode);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), ApiKey());
        var normalized = JsonObject.Create(raw)!;
        // Jev selects a label. Only project it onto the ordered numeric scale for the typed Decisions contract.
        if (normalized["answers"] is JsonArray answers)
            foreach (var (answer, question) in answers.Zip(request.Questions))
                if (question is OpenAIDecisionScoreQuestion scale && answer is JsonObject score && score["type"]?.ToString() == "score")
                {
                    var indices = scale.Levels.Select((level, index) => (level.Label, index)).ToDictionary(x => x.Label, x => x.index);
                    int Index(JsonNode? value) => value is JsonValue node && node.TryGetValue<string>(out var label) && indices.TryGetValue(label, out var i)
                        ? i : throw new JsonException("Unknown Hopscotch score label.");
                    score["score"] = Index(score["score"]);
                    if (score["probabilities"] is JsonArray distribution)
                        foreach (var item in distribution.OfType<JsonObject>()) item["value"] = Index(item["label"]);
                }
        var wire = JsonSerializer.SerializeToElement(normalized);
        OpenAICompatibleDecisions.ValidateResult(wire, request);
        var result = wire.Deserialize<OpenAIDecisionResponse>(DecisionRequests.Json)!;
        var receipt = await ReceiptAsync(response, ct);
        var metadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, raw), receipt.Cost);
        (result.AdditionalProperties ??= [])["providerMetadata"] = JsonSerializer.SerializeToElement(metadata);
        var safe = NativeHttp.SafeResponseMetadataHeaders(response).ToDictionary(p => p.Key, p => (string?)p.Value);
        return (result, raw, safe);
    }
}
