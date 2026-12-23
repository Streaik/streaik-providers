using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PlungeAIRegistration
{
    public static IServiceCollection AddPlungeAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PlungeAIProvider.Id, "https://api.plungeai.com/v1/");
        return services.AddProvider<PlungeAIProvider>(PlungeAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class PlungeAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IMessagesProvider, IResponsesProvider
{
    internal const string Id = "plungeai";
    private const string AgentPrefix = "agent/";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01", messagesApiKeyOnly: true,
        providerOptionsEnvelope: true);
    private readonly PlungeAIAgents agents = new(clients, credentials, protection);

    internal static bool IsAgent(string model) => model.StartsWith(AgentPrefix, StringComparison.Ordinal);
    internal static string AgentModelId(string id) => AgentPrefix + id;
    internal static string AgentId(string model) => model[AgentPrefix.Length..];

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct)) yield return model;
        await foreach (var model in agents.ListModelsAsync(ct)) yield return model;
    }

    protected override string ReadModelType(JsonElement model)
        => Property(Property(model, "capabilities"), "embedding").ValueKind == JsonValueKind.True ? "embedding" : "language";

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);

    protected override int? ReadMaxTokens(JsonElement model)
        => Property(model, "max_output") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var max)
            ? max : base.ReadMaxTokens(model);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => agents.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => agents.StreamResponseAsync(request, headers, ct);
}
