using System.Buffers.Text;
using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers;

internal abstract partial class OpenCodeInferenceProvider
{
    private const int MaxChoices = 52;
    private const int MaxLevels = 10;

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        await RequireModelAsync(request.Model, "decision", ct);
        if (DecisionRequests.Options(request, ProviderId).Any())
            throw new ProviderRequestException("OpenCode Console decisions do not accept provider options.", 422);
        var state = request.State switch
        {
            [DecisionJsonPart json] => json.Value,
            [DecisionTextPart text] => JsonSerializer.SerializeToElement(DecisionRequests.PartText(text)),
            _ => JsonSerializer.SerializeToElement(request.State.Select(StatePart), DecisionRequests.Json)
        };
        if (state.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new ProviderRequestException("OpenCode Console requires decision state.");
        var questions = request.Questions.ToDictionary(pair => pair.Key, pair => Question(pair.Value), StringComparer.Ordinal);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, "systemone/v1/systemone",
            new { model = request.Model, state, questions }, Bearer(key), headers, DecisionRequests.Json, ct);
        if (!string.Equals(RequiredModel(raw), request.Model, StringComparison.Ordinal))
            throw new JsonException("OpenCode Console returned a different decision model.");
        var native = Property(raw, "answers");
        if (native.ValueKind != JsonValueKind.Object || native.EnumerateObject().Count() != questions.Count
            || native.EnumerateObject().Select(pair => pair.Name).Distinct(StringComparer.Ordinal).Count() != questions.Count)
            throw new JsonException("OpenCode Console must answer each question exactly once.");
        var answers = request.Questions.ToDictionary(pair => pair.Key, pair => ReadAnswer(pair.Value, Property(native, pair.Key)), StringComparer.Ordinal);
        var usage = Property(raw, "usage");
        var result = Sdk(ProviderId, request.Model, NativeMediaOptions.SafeResult(raw, key), NativeHttp.SafeResponseMetadataHeaders(responseHeaders),
            answers, Integer(usage, "input_tokens"), Integer(usage, "output_tokens"));
        result.ProviderMetadata = ReportedProviderCost.Attach(result.ProviderMetadata, OpenCodeCost(raw));
        return result;
    }

    private static object StatePart(DecisionStatePart state)
    {
        if (state is not DecisionFilePart file || file.Data is DecisionFileText)
            return new { type = "text", text = DecisionRequests.PartText(state) };
        if (file.ProviderOptions?.Count > 0) throw new ProviderRequestException("Decision file options must be supplied in native state.");
        if (file.MediaType.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '+' or '-' or '.')))
            throw new ProviderRequestException("Invalid decision media type.");
        var uri = file.Data switch
        {
            DecisionFileBytes bytes when Base64.IsValid(bytes.Data, out var length) && length > 0 => $"data:{file.MediaType};base64,{bytes.Data}",
            DecisionFileUrl remote when remote.Url.IsAbsoluteUri && remote.Url.Scheme == "https" && remote.Url.UserInfo.Length == 0 => remote.Url.AbsoluteUri,
            DecisionFileUrl inline when inline.OriginalUrl?.StartsWith($"data:{file.MediaType};base64,", StringComparison.Ordinal) == true => inline.OriginalUrl,
            _ => throw new ProviderRequestException("Decision media requires inline bytes or a public HTTPS URL.")
        };
        if (file.MediaType.StartsWith("image/", StringComparison.Ordinal)) return new { type = "image_url", image_url = new { url = uri } };
        if (file.MediaType.StartsWith("video/", StringComparison.Ordinal)) return new { type = "video_url", video_url = new { url = uri } };
        if (file.MediaType == "application/pdf") return new { type = "file", file = new { filename = file.Filename ?? "document.pdf", file_data = uri } };
        if (file.MediaType.StartsWith("audio/", StringComparison.Ordinal) && uri.StartsWith("data:", StringComparison.Ordinal))
            return new { type = "input_audio", input_audio = new { data = uri[(uri.IndexOf(',') + 1)..], format = file.MediaType[6..] switch
                { "mpeg" => "mp3", "x-wav" => "wav", var format => format } } };
        throw new ProviderRequestException("OpenCode does not support this decision media input.");
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        await RequireModelAsync(request.Model, "decision", ct);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "openai/v1/decisions", request, Bearer(key), headers, DecisionRequests.Json, ct);
        var result = NativeMediaOptions.SafeResult(raw, key).Deserialize<OpenAIDecisionResponse>(DecisionRequests.Json)
            ?? throw new JsonException("OpenCode returned no decision response.");
        (result.AdditionalProperties ??= new())["providerMetadata"] = JsonSerializer.SerializeToElement(
            ReportedProviderCost.Attach(NativeMediaOptions.Metadata(ProviderId, NativeMediaOptions.SafeResult(raw, key)), OpenCodeCost(raw)), DecisionRequests.Json);
        return result;
    }

    private static Dictionary<string, object?> Question(DecisionQuestion question)
    {
        if (question.Instructions?.Value is not { ValueKind: JsonValueKind.String } instructions)
            throw new ProviderRequestException("OpenCode Console decision instructions must be text.", 422);
        var payload = new Dictionary<string, object?> { ["type"] = NativeType(question), ["instructions"] = instructions.GetString() };
        switch (question)
        {
            case DecisionBooleanQuestion { Criteria: null }:
                break;
            case DecisionChoiceQuestion { Criteria.Count: >= 2 and <= MaxChoices } choice when choice.Criteria.All(item =>
                !string.IsNullOrWhiteSpace(item.Key) && (item.Value is null || item.Value.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null)):
                payload["criteria"] = choice.Criteria;
                break;
            case DecisionScoreQuestion { Criteria.Count: >= 2 and <= MaxLevels } score
                when score.Criteria.All(level => level?.Value.ValueKind == JsonValueKind.String):
                payload["criteria"] = score.Criteria;
                break;
            default:
                throw new ProviderRequestException("OpenCode Console accepts predicates without criteria, 2–52 named text choices, or 2–10 text score levels.", 422);
        }
        return payload;
    }

    private static DecisionAnswer ReadAnswer(DecisionQuestion question, JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object || Property(answer, "type").ValueKind != JsonValueKind.Undefined && String(answer, "type") != NativeType(question))
            throw new JsonException("OpenCode Console answer type does not match its question.");
        if (question is DecisionBooleanQuestion) return new DecisionBooleanAnswer { Probability = Probability(Property(answer, "noul")) };

        _ = Probability(Property(answer, "confidence"));
        if (question is DecisionChoiceQuestion choice)
        {
            var probabilities = ReadDistribution(answer, choice.Criteria.Keys);
            var selected = String(answer, "choice");
            if (selected is null || !probabilities.TryGetValue(selected, out var value) || value + 1e-6 < probabilities.Values.Max())
                throw new JsonException("OpenCode Console returned an invalid choice.");
            return new DecisionChoiceAnswer { Choice = selected, Probabilities = probabilities };
        }
        if (question is DecisionScoreQuestion score)
        {
            var keys = Enumerable.Range(0, score.Criteria.Count).Select(DecisionRequests.Index).ToArray();
            var probabilities = ReadDistribution(answer, keys);
            var legend = Property(answer, "legend");
            if (legend.ValueKind != JsonValueKind.Object || legend.EnumerateObject().Count() != keys.Length
                || keys.Any(key => Property(legend, key).ValueKind != JsonValueKind.String))
                throw new JsonException("OpenCode Console returned an invalid score legend.");
            var value = Number(Property(answer, "score"));
            if (value < 0 || value > keys.Length - 1 || Math.Abs(value - keys.Select((key, j) => probabilities[key] * j).Sum()) > 1e-6)
                throw new JsonException("OpenCode Console returned an invalid weighted score.");
            return new DecisionScoreAnswer { Score = value, Probabilities = probabilities };
        }
        throw new JsonException("OpenCode Console returned an unsupported answer.");
    }

    private static Dictionary<string, double> ReadDistribution(JsonElement answer, IEnumerable<string> keys)
        => Property(answer, "probabilities") is { ValueKind: JsonValueKind.Object } map
            ? Distribution(map.EnumerateObject().Select(pair => (pair.Name, Probability(pair.Value))), keys)
            : throw new JsonException("OpenCode Console returned no probability distribution.");

    private static string NativeType(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;
}
