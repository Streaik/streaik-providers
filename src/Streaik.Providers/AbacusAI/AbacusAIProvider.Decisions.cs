using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AbacusAI;

internal sealed partial class AbacusAIProvider : IDecisionsProvider
{
    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideAsync(client, "decisions", ApiKey(), request, headers, ct, ValidateDecision, NormalizeDecision);
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ProviderOptions?.TryGetValue(Id, out var options) == true &&
            (options.ValueKind != JsonValueKind.Object || options.EnumerateObject().Any()))
            throw new ProviderRequestException("AbacusAI Decisions does not support provider options.");
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideAsync(client, "decisions", ApiKey(), Id, request, headers, ct, ValidateDecision, NormalizeDecision);
    }

    private static void ValidateDecision(OpenAIDecisionRequest request, JsonElement? rawInput)
    {
        if (request.Model is not ("gpt-6-luna" or "jev-latest"))
            throw new ProviderRequestException("Unsupported AbacusAI decision model.", 422);
        if (request.Questions.Count is < 1 or > 10 || request.Questions.Any(question => string.IsNullOrWhiteSpace(question.Name))
            || request.Questions.Select(question => question.Name).Distinct(StringComparer.Ordinal).Count() != request.Questions.Count)
            throw new ProviderRequestException("AbacusAI Decisions requires 1–10 questions with unique, non-empty names.");
        if (request.SafetyIdentifier is not null || request.AdditionalProperties?.Count > 0)
            throw new ProviderRequestException("AbacusAI Decisions does not support safety_identifier or additional request fields.");
        if ((rawInput?.GetRawText() ?? JsonSerializer.Serialize(request.Input, DecisionRequests.Json)).Length > 512_000
            || JsonSerializer.Serialize(request.Questions, DecisionRequests.Json).Length > 512_000)
            throw new ProviderRequestException("AbacusAI Decisions exceeds the input or question size limit.", 413);
        if (request.Input.Text is { Length: 0 }) throw new ProviderRequestException("AbacusAI Decisions input cannot be empty.");
        if (request.Model == "jev-latest" && request.Input.Items?.Any(item => item is OpenAIDecisionInputMessage message
            && message.Content.Parts?.Any(part => part is not OpenAIDecisionInputText) == true) == true)
            throw new ProviderRequestException("AbacusAI jev-latest Decisions supports text input only.", 422);
    }

    private static JsonElement NormalizeDecision(JsonElement body)
    {
        var usage = Property(body, "usage");
        if (usage.ValueKind != JsonValueKind.Object) return body;
        var normalized = Copy(body)!.AsObject();
        var adjusted = normalized["usage"]!.AsObject();
        if (!adjusted.ContainsKey("output_tokens")) adjusted["output_tokens"] = 0;
        if (!adjusted.ContainsKey("total_tokens") && Property(usage, "input_tokens") is { ValueKind: JsonValueKind.Number } input
            && input.TryGetInt32(out var inputTokens) && adjusted["output_tokens"] is JsonValue output && output.TryGetValue<int>(out var outputTokens))
        {
            try { adjusted["total_tokens"] = checked(inputTokens + outputTokens); }
            catch (OverflowException error) { throw new JsonException("Decision usage token counts exceed the supported range.", error); }
        }
        return JsonSerializer.SerializeToElement(normalized, Json);
    }
}
