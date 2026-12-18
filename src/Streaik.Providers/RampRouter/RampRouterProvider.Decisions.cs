using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class RampRouterProvider
{
    private const string MissingConfidence = "RampRouter omitted confidence; zero is a required placeholder, not an inferred confidence.";

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ConsumeNonStreamingOption(request.AdditionalProperties);
        using var client = CreateClient();
        var key = ApiKey();
        var missing = false;
        var result = await OpenAICompatibleDecisions.DecideAsync(client, "decisions", key, request, headers, ct,
            ValidateDecision, body => NormalizeDecision(NativeMediaOptions.SafeResult(body, key), out missing));
        if (missing)
            (result.AdditionalProperties ??= new())["warnings"] = JsonSerializer.SerializeToElement(Warnings(result.AdditionalProperties?.GetValueOrDefault("warnings") ?? default));
        return result;
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ProviderOptions?.GetValueOrDefault(Id) is { ValueKind: JsonValueKind.Object } options
            && Property(options, "stream").ValueKind == JsonValueKind.False)
            request.ProviderOptions[Id] = JsonSerializer.SerializeToElement(options.EnumerateObject()
                .Where(option => option.Name != "stream").ToDictionary(option => option.Name, option => option.Value));
        using var client = CreateClient();
        var key = ApiKey();
        var missing = false;
        var result = await OpenAICompatibleDecisions.DecideAsync(client, "decisions", key, Id, request, headers, ct,
            ValidateDecision, body => NormalizeDecision(NativeMediaOptions.SafeResult(body, key), out missing), sanitizeMetadata: true);
        var warnings = Property(result.ProviderMetadata?.GetValueOrDefault(Id) ?? default, "warnings");
        result.Warnings = missing ? Warnings(warnings) : Array(warnings).Select(value => (object)value).ToArray();
        return result;
    }

    private static void ConsumeNonStreamingOption(Dictionary<string, JsonElement>? options)
    {
        if (options?.GetValueOrDefault("stream").ValueKind == JsonValueKind.False) options.Remove("stream");
    }

    private static bool IsJev(string model) => model.Split(':').Any(part => part[(part.LastIndexOf('/') + 1)..]
        .StartsWith("jev-", StringComparison.OrdinalIgnoreCase));

    private static void ValidateDecision(OpenAIDecisionRequest request, JsonElement? rawInput)
    {
        var parts = request.Model.Split(':');
        if (parts.Length >= 3 && parts[^1] is not ("auto" or "default"))
            throw new ProviderRequestException("RampRouter Decisions supports only auto or default service tiers.", 422);
        foreach (var (name, value) in request.AdditionalProperties ?? [])
            if (!(name == "metadata" && value.ValueKind == JsonValueKind.Object
                || name == "service_tier" && value.ValueKind == JsonValueKind.String && value.GetString() is "auto" or "default"))
                throw new ProviderRequestException($"RampRouter Decisions does not support option '{name}' with this value.", 422);

        if (!IsJev(request.Model)) return;
        if (request.Questions.Any(q => string.IsNullOrWhiteSpace(q.Name)) ||
            request.Questions.Select(q => q.Name).Distinct(StringComparer.Ordinal).Count() != request.Questions.Count)
            throw new ProviderRequestException("RampRouter Jev requires unique, nonempty question names.");
        var input = rawInput ?? JsonSerializer.SerializeToElement(request.Input, DecisionRequests.Json);
        if (Array(input).Any(item => String(item, "type") == "input_image"
            || Array(Property(item, "content")).Any(part => String(part, "type") == "input_image")))
            throw new ProviderRequestException("RampRouter Jev supports text input only.", 422);
    }

    private static JsonElement NormalizeDecision(JsonElement body, out bool missing)
    {
        missing = false;
        var (input, output) = DecisionResults.Usage(body);
        var normalized = Copy(body)!.AsObject();
        var usage = normalized["usage"]!.AsObject();
        if (!usage.ContainsKey("total_tokens"))
        {
            if ((long)input + output > int.MaxValue) throw new JsonException("RampRouter decision token counts exceed the supported range.");
            usage["total_tokens"] = input + output;
        }
        if (normalized["answers"] is JsonArray answers)
            foreach (var answer in answers.OfType<JsonObject>())
                if (answer["type"]?.ToString() is "choice" or "score" && !answer.ContainsKey("confidence"))
                {
                    missing = true;
                    answer["confidence"] = 0;
                }
        return JsonSerializer.SerializeToElement(normalized, Json);
    }

    private static object[] Warnings(JsonElement upstream) =>
        [.. Array(upstream).Select(value => (object)value), new { type = "other", message = MissingConfidence }];
}
