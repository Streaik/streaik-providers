using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SiemaAIRegistration
{
    public static IServiceCollection AddSiemaAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SiemaAIProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.siema-ai.pl/v1/");
            client.Timeout = TimeSpan.FromMinutes(11);
        });
        return services.AddProvider<SiemaAIProvider>(SiemaAIProvider.Id);
    }
}

internal sealed class SiemaAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IDecisionsProvider
{
    internal const string Id = "siema_ai";
    internal DirectSystemOneProvider DecisionAdapter { get; } = new DecisionsAdapter(clients, credentials);
    protected override Func<JsonElement, string?> NativeErrorCode => body => String(Property(body, "error"), "code");

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct);
        var seen = new HashSet<(string, string)>();
        foreach (var row in Array(Property(catalog, "data")))
        foreach (var capability in Array(Property(row, "capabilities")))
        {
            var type = capability.GetString() switch { "chat" => "language", "embeddings" => "embedding", "decisions" => "decision", _ => null };
            if (type is not null && Describe(row, type) is { } model && seen.Add((model.Id, type))) yield return model;
        }
    }

    private static Model? Describe(JsonElement row, string type) => String(row, "id") is { Length: > 0 } id ? new()
    {
        Id = id, Name = id, Type = type, OwnedBy = String(row, "owned_by") ?? Id,
        ContextWindow = ProviderModelJson.ReadInt32(row, "context_length"),
        MaxTokens = type == "language" ? ProviderModelJson.ReadInt32(row, "max_output_tokens") : null
    } : null;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        var body = base.ChatPayload(request, stream);
        if (stream)
        {
            var options = body.GetValueOrDefault("stream_options");
            var fields = options.ValueKind == JsonValueKind.Object ? options.Deserialize<Dictionary<string, JsonElement>>()! : new();
            NativeMediaOptions.Set(fields, "include_usage", true);
            NativeMediaOptions.Set(body, "stream_options", fields);
        }
        return body;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var finished = new Dictionary<int, bool>();
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            if (part.AdditionalProperties?.ContainsKey("error") == true) { yield return part; yield break; }
            if (part.Choices is not null)
                foreach (var choice in part.Choices) finished[choice.Index] = !string.IsNullOrEmpty(choice.FinishReason);
            yield return part;
        }
        if (finished.Count == 0 || finished.ContainsValue(false)) throw new IOException("Incomplete siema_ai completion.");
    }

    internal static decimal? Cost(JsonElement micros) => micros.ValueKind == JsonValueKind.Number && micros.TryGetInt64(out var value)
        && value >= 0 ? value / 1_000_000m : null;

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);
    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);

    private sealed class DecisionsAdapter(IHttpClientFactory clients, IProviderCredentials credentials)
        : HostedSystemOneProvider(clients, credentials, Id)
    {
        protected override string ModelsPath => "models";
        protected override string ModelsField => "data";
        protected override Model? DescribeModel(JsonElement row) => Array(Property(row, "capabilities")).Any(c => c.GetString() == "decisions")
            ? Describe(row, "decision") : null;
        protected override string DecisionPath => "systemone";
        protected override int QuestionLimit => 32;
        protected override int ChoiceLimit(string model) => 20;
        protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
        protected override string? ResponseId(JsonElement body, Dictionary<string, string?> headers) => headers.GetValueOrDefault("X-Request-Id");
        protected override decimal? ResponseCost(JsonElement body, Dictionary<string, string?> headers)
            => Cost(Property(Property(body, "usage"), "cost_micro_pln"));
        protected override JsonElement BuildPayload(string model, JsonElement state, JsonElement images, JsonElement textState,
            Dictionary<string, object> questions) => JsonSerializer.SerializeToElement(new { model, state, questions }, WireJson);
    }
}
