using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers.Hanzo;

public static class HanzoProviderRegistration
{
    public static IServiceCollection AddHanzo(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HanzoProvider.Id, "https://api.hanzo.ai/v1/");
        return services.AddProvider<HanzoProvider>(HanzoProvider.Id);
    }
}

internal sealed class HanzoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IDecisionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "hanzo";
    public bool UsesScopedChatOptions => true;
    private static readonly JsonSerializerOptions Json = DecisionRequests.Json;
    protected override bool AcceptChatOptionEnvelopes => true;

    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Hanzo Decisions requires the typed state/questions contract at /api/decisions.", 422);

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.Questions.Count > 100) throw new ProviderRequestException("Hanzo supports at most 100 decision questions.");
        // Hanzo's typed state endpoint expects message-shaped evidence, even for a single text part.
        var state = JsonSerializer.SerializeToNode(DecisionRequests.Messages(request.State), Json);

        var questions = new JsonObject();
        foreach (var (id, question) in request.Questions)
        {
            var native = new JsonObject { ["type"] = NativeType(question), ["instructions"] = JsonSerializer.SerializeToNode(question.Instructions, Json) };
            var criteria = question switch
            {
                DecisionBooleanQuestion boolean => JsonSerializer.SerializeToNode(boolean.Criteria, Json),
                DecisionChoiceQuestion choice when choice.Criteria.Count >= 2 => JsonSerializer.SerializeToNode(choice.Criteria, Json),
                DecisionScoreQuestion score when score.Criteria.All(level => level is not null) => JsonSerializer.SerializeToNode(score.Criteria, Json),
                _ => throw new ProviderRequestException($"Unsupported criteria for Hanzo question '{id}'.")
            };
            if (criteria is not null) native["criteria"] = criteria;
            questions[id] = native;
        }

        var payload = new JsonObject { ["model"] = request.Model, ["state"] = state, ["questions"] = questions };
        foreach (var option in DecisionRequests.Options(request, Id))
        {
            if (option.Name is "user" or "session_id")
            {
                if (option.Value.ValueKind != JsonValueKind.String || option.Value.GetString()!.Length > 256)
                    throw new ProviderRequestException($"Hanzo '{option.Name}' must be a string of at most 256 characters.");
            }
            else if (option.Name is not ("provider" or "trace"))
                throw new ProviderRequestException($"Hanzo Decisions does not support option '{option.Name}'.");
            payload[option.Name] = JsonNode.Parse(option.Value.GetRawText());
        }

        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "decisions", payload, NativeHttp.Bearer(key), headers, Json, ct);
        var body = NativeMediaOptions.SafeResult(raw, key);
        var nativeAnswers = Property(body, "answers");
        if (nativeAnswers.ValueKind != JsonValueKind.Object || nativeAnswers.EnumerateObject().Count() != request.Questions.Count
            || nativeAnswers.EnumerateObject().Select(pair => pair.Name).Distinct(StringComparer.Ordinal).Count() != request.Questions.Count)
            throw new JsonException("Hanzo must return exactly one answer per question.");
        var answers = request.Questions.ToDictionary(pair => pair.Key, pair => ReadAnswer(Property(nativeAnswers, pair.Key), pair.Value), StringComparer.Ordinal);
        var (input, output) = Usage(body);
        return Sdk(Id, RequiredModel(body), body, NativeHttp.SafeResponseMetadataHeaders(upstream), answers, input, output);
    }

    private static string NativeType(DecisionQuestion question) => question is DecisionBooleanQuestion ? "noul" : question.Type;

    private static DecisionAnswer ReadAnswer(JsonElement answer, DecisionQuestion question)
    {
        if (String(answer, "type") != NativeType(question)) throw new JsonException("Hanzo answer type does not match the question.");
        if (question is DecisionBooleanQuestion) return new DecisionBooleanAnswer { Probability = Probability(Property(answer, "noul")) };
        _ = Probability(Property(answer, "confidence"));
        var map = Property(answer, "probabilities");
        if (map.ValueKind != JsonValueKind.Object) throw new JsonException("Missing Hanzo probabilities.");
        var probabilities = map.EnumerateObject().Select(pair => (pair.Name, Probability(pair.Value)));
        if (question is DecisionChoiceQuestion choice)
        {
            var distribution = Distribution(probabilities, choice.Criteria.Keys);
            if (String(answer, "choice") is not { } selected || !distribution.TryGetValue(selected, out var probability)
                || probability + 1e-6 < distribution.Values.Max()) throw new JsonException("Invalid Hanzo choice.");
            return new DecisionChoiceAnswer { Choice = selected, Probabilities = distribution };
        }
        var score = (DecisionScoreQuestion)question;
        var keys = Enumerable.Range(0, score.Criteria.Count).Select(DecisionRequests.Index).ToArray();
        var weights = Distribution(probabilities, keys);
        var legend = Property(answer, "legend");
        if (legend.ValueKind != JsonValueKind.Object || legend.EnumerateObject().Count() != keys.Length
            || keys.Any(key => String(legend, key) is null)) throw new JsonException("Invalid Hanzo score legend.");
        var value = Number(Property(answer, "score"));
        if (value < 0 || value > keys.Length - 1 || Math.Abs(value - weights.Sum(pair => int.Parse(pair.Key, CultureInfo.InvariantCulture) * pair.Value)) > 1e-6)
            throw new JsonException("Invalid Hanzo weighted score.");
        return new DecisionScoreAnswer { Score = value, Probabilities = weights };
    }
}
