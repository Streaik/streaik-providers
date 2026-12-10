using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class IsaacusProvider
{
    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await ClassifyAsync(request, headers, ct)).Result;

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var mapped = DecisionRequests.ToOpenAI(request, Id, out _);
        var (result, body, upstream) = await ClassifyAsync(mapped, headers, ct);
        var answers = request.Questions.Zip(result.Answers).ToDictionary(pair => pair.First.Key,
            pair => OpenAICompatibleDecisions.MapAnswer(pair.First.Value, pair.Second), StringComparer.Ordinal);
        return DecisionResults.Sdk(Id, result.Model, body, upstream, answers, result.Usage.InputTokens, result.Usage.OutputTokens);
    }

    private async Task<(OpenAIDecisionResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> ClassifyAsync(
        OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null)
            throw new ProviderRequestException("Isaacus classification does not support safety or prompt-cache options.");
        if (request.Questions.Any(q => q is not OpenAIDecisionPredicateQuestion || string.IsNullOrWhiteSpace(q.InstructionContent.Text)))
            throw new ProviderRequestException("Isaacus classification supports predicate questions with text instructions only.");

        var text = DecisionText(request.Input);
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Isaacus classification requires nonempty text.");
        var options = request.AdditionalProperties ?? [];
        if (options.Keys.Any(key => key.Equals("query", StringComparison.OrdinalIgnoreCase)
            || key.Equals("texts", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("Isaacus options cannot override classification inputs.");
        var payload = Options(options, "model", "query", "texts");
        payload["model"] = Element(request.Model);
        payload["texts"] = Element(new[] { text });
        var answers = new List<OpenAIDecisionAnswer>();
        var responses = new List<JsonElement>();
        var tokens = 0;
        var upstream = new Dictionary<string, string?>();
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        foreach (var question in request.Questions)
        {
            payload["query"] = Element(question.InstructionContent.Text!);
            var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, "classifications/universal", payload,
                h => h.Authorization = new("Bearer", key), headers, Json, ct);
            tokens = checked(tokens + InputTokens(body));
            var classifications = Property(body, "classifications");
            if (classifications.ValueKind != JsonValueKind.Array || classifications.GetArrayLength() != 1)
                throw new JsonException("Isaacus must return one classification per input.");
            var classification = classifications[0];
            _ = Index(classification, 1, new HashSet<int>());
            answers.Add(new OpenAIDecisionPredicateAnswer
            {
                Name = question.Name, Probability = DecisionResults.Probability(Property(classification, "score"))
            });
            responses.Add(NativeMediaOptions.SafeResult(body, key));
            upstream = NativeHttp.SafeResponseMetadataHeaders(responseHeaders);
        }
        var metadata = Element(new { classifications = responses });
        return (new OpenAIDecisionResponse
        {
            Model = request.Model, Answers = answers, Usage = new() { InputTokens = tokens, OutputTokens = 0, TotalTokens = tokens },
            AdditionalProperties = new() { ["providerMetadata"] = Element(NativeMediaOptions.Metadata(Id, metadata)) }
        }, metadata, upstream);
    }

    private static string DecisionText(OpenAIDecisionInput input)
    {
        if (input.Text is { } text) return text;
        var parts = new List<string>();
        foreach (var item in input.Items ?? [])
        {
            if (item is not OpenAIDecisionInputMessage message)
                throw new ProviderRequestException("Isaacus classification supports text and JSON messages only.");
            if (message.Content.Text is { } content) parts.Add(content);
            else foreach (var part in message.Content.Parts ?? [])
                parts.Add(part switch
                {
                    OpenAIDecisionInputText value => value.Text,
                    OpenAIDecisionOutputText value => value.Text,
                    OpenAIDecisionInputJson value => value.Data.GetRawText(),
                    _ => throw new ProviderRequestException("Isaacus classification supports text and JSON messages only.")
                });
        }
        return string.Join("\n", parts);
    }
}
