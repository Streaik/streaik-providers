using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class WaibeeRegistration
{
    public static IServiceCollection AddWaibee(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WaibeeProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.waibee.com/v1/");
            client.Timeout = TimeSpan.FromMinutes(5);
        });
        return services.AddProvider<WaibeeProvider>(WaibeeProvider.Id, "anthropic-version");
    }
}

internal sealed partial class WaibeeProvider : CompatibleChatEmbeddingProvider, IResponsesProvider, IMessagesProvider, IDecisionsProvider
{
    internal const string Id = "waibee";
    private readonly BearerTextEndpoints text;
    private readonly WaibeeDecisions decisions;

    public WaibeeProvider(IHttpClientFactory clients, IProviderCredentials credentials) : base(clients, credentials, Id, "")
    {
        text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
            messagesApiKeyOnly: true, providerOptionsEnvelope: true, legacyMetadata: true, errorCode: Code);
        decisions = new(clients, credentials, this);
    }

    private static string? Code(JsonElement body) => String(Property(body, "error"), "code");
    protected override Func<JsonElement, string?> NativeErrorCode => Code;
    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    // Both availability and prices depend on the caller's key. Only reuse within this scope.
    private JsonElement? catalog;
    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        if (catalog is { } current) return current;
        using var client = CreateClient();
        return catalog ??= await NativeHttp.GetAsync<JsonElement>(client, "models?output_modalities=all", Bearer(key), ct);
    }

    protected override IEnumerable<string?> ReadModelTypes(JsonElement row) => String(row, "model_class") switch
    {
        "chat" => ["language"], "decision" => ["decision"], "embedding" => ["embedding"], _ => []
    };
    protected override int? ReadMaxTokens(JsonElement row) => ProviderModelJson.ReadInt32(row, "max_completion_tokens");
    protected override string? ReadModelDescription(JsonElement row)
        => string.Join("; ", new[] { "capabilities", "reasoning" }.Where(field => Property(row, field).ValueKind == JsonValueKind.Object)
            .Select(field => $"{field}: {Property(row, field)}"));

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);
    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);
}
