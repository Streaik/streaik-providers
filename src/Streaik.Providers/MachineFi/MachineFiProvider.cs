using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.MachineFi;

public static class MachineFiRegistration
{
    public static IServiceCollection AddMachineFi(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MachineFiProvider.Id, "https://platform.machinefi.com/");
        return services.AddProvider<MachineFiProvider>(MachineFiProvider.Id, "Idempotency-Key");
    }
}

internal sealed class MachineFiProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IDecisionsProvider, IModelListingProvider
{
    internal const string Id = "machinefi";
    private const string NativeModel = "trio-spark-v1.3", Idempotency = "Idempotency-Key";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        yield return new() { Id = NativeModel, Object = "model", Type = "decision", OwnedBy = "MachineFi", Name = "Trio-Spark v1.3",
            Description = "MachineFi Trio-Spark v1.3 decision model for text and visual action selection." };
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.Questions is not [OpenAIDecisionChoiceQuestion { Choices.Count: >= 2 and <= 8 } question]
            || question.Choices.Any(choice => choice.Value.Value.ValueKind != JsonValueKind.String)) throw InvalidQuestion();
        if (request.PromptCacheKey is not null || request.PromptCacheOptions is not null || request.SafetyIdentifier is not null || request.AdditionalProperties is { Count: > 0 })
            throw new ProviderRequestException("MachineFi Decisions does not support additional fields, cache options, or safety identifiers.", 422);

        var task = question.InstructionContent.Text ?? JsonSerializer.Serialize(question.InstructionContent, Json);
        var state = JsonSerializer.SerializeToElement(request.Input, Json);
        var choices = question.Choices.Select(choice => new Choice(choice.Value.Value.GetString()!, choice.Description)).ToArray();
        var result = await ExecuteAsync(request.Model, task, state, choices, headers, ct);
        var input = result.Input ?? 0;
        var output = result.Output ?? 0;
        return new()
        {
            Model = result.Model,
            Answers = [new OpenAIDecisionChoiceAnswer { Name = question.Name, Choice = new(result.Selected),
                Confidence = result.Probabilities[result.Selected], Probabilities = result.Probabilities.Select(pair =>
                    new OpenAIDecisionChoiceProbability { Value = new(pair.Key), Probability = pair.Value }).ToArray() }],
            Usage = new() { InputTokens = input, OutputTokens = output, TotalTokens = checked(input + output) },
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, result.Body), Json) }
        };
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        DecisionRequests.Validate(request);
        if (request.Questions.Count != 1 || request.Questions.Single().Value is not DecisionChoiceQuestion { Criteria.Count: >= 2 and <= 8 } question)
            throw InvalidQuestion();
        if (DecisionRequests.Options(request, Id).Any())
            throw new ProviderRequestException("MachineFi Decisions does not support provider options.", 422);

        var choices = question.Criteria.Select(pair => new Choice(pair.Key, pair.Value is { } value ? Render(value.Value) : null)).ToArray();
        var result = await ExecuteAsync(request.Model, Render(question.Instructions!.Value), DecisionRequests.State(request), choices, headers, ct);
        var sdk = Sdk(Id, result.Model, result.Body, result.Headers, new()
        {
            [request.Questions.Single().Key] = new DecisionChoiceAnswer { Choice = result.Selected, Probabilities = result.Probabilities }
        }, result.Input ?? 0, result.Output ?? 0);
        sdk.Usage = new() { InputTokens = result.Input, OutputTokens = result.Output };
        return sdk;
    }

    private async Task<NativeResult> ExecuteAsync(string model, string task, JsonElement state, Choice[] choices,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != NativeModel) throw new ProviderRequestException("Unknown MachineFi Decisions model.", 422);
        if (string.IsNullOrWhiteSpace(task) || choices.Any(choice => string.IsNullOrWhiteSpace(choice.Id))) throw InvalidQuestion();

        var idempotency = headers.FirstOrDefault(pair => pair.Key.Equals(Idempotency, StringComparison.OrdinalIgnoreCase)).Value;
        if (idempotency is not null && (string.IsNullOrWhiteSpace(idempotency) || idempotency.Length > 255 || idempotency.Any(char.IsControl)))
            throw new ProviderRequestException("Invalid MachineFi Idempotency-Key.", 422);
        var outbound = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Idempotency] = idempotency ?? Guid.NewGuid().ToString("D") };
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "api/spark/v1/decisions", new { model, task, state, choices },
            NativeHttp.Bearer(key), outbound, Json, ct);
        body = NativeMediaOptions.SafeResult(body, key);

        var choiceValue = DecisionResults.Property(body, "choice");
        var selected = DecisionResults.String(body, "choice_id") ?? DecisionResults.String(body, "choice") ?? DecisionResults.String(choiceValue, "id");
        if (selected is null || choices.All(choice => choice.Id != selected)) throw new JsonException("MachineFi returned an unknown choice ID.");
        var probabilities = Distribution(ProbabilityFields(DecisionResults.Property(body, "probabilities")), choices.Select(choice => choice.Id));
        var usage = DecisionResults.Property(body, "usage");
        if (usage.ValueKind != JsonValueKind.Object) throw new JsonException("MachineFi Decisions response is missing usage.");
        return new(DecisionResults.String(body, "model") ?? NativeModel, selected, probabilities,
            Tokens(usage, "input_tokens", "inputTokens"), Tokens(usage, "output_tokens", "outputTokens"), body, upstream);
    }

    private static IEnumerable<(string Key, double Probability)> ProbabilityFields(JsonElement probabilities) => probabilities.ValueKind switch
    {
        JsonValueKind.Object => probabilities.EnumerateObject().Select(pair => (pair.Name, Probability(pair.Value))),
        JsonValueKind.Array => probabilities.EnumerateArray().Select(item =>
            (DecisionResults.String(item, "id") ?? DecisionResults.String(item, "choice_id") ?? throw new JsonException("Missing MachineFi probability ID."),
                Probability(DecisionResults.Property(item, "probability")))),
        _ => throw new JsonException("MachineFi Decisions response is missing probabilities.")
    };

    private static int? Tokens(JsonElement usage, string native, string alternate)
        => usage.TryGetProperty(native, out _) ? Integer(usage, native) : usage.TryGetProperty(alternate, out _) ? Integer(usage, alternate) : null;

    private static ProviderRequestException InvalidQuestion() => new("MachineFi Trio-Spark requires one choice question with two to eight string choices.", 422);
    private static string Render(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    private sealed record Choice(string Id, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description);
    private sealed record NativeResult(string Model, string Selected, Dictionary<string, double> Probabilities,
        int? Input, int? Output, JsonElement Body, Dictionary<string, string?> Headers);
}
