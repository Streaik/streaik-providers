using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Keln;

public static class KelnRegistration
{
    public static IServiceCollection AddKeln(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KelnProvider.Id, "https://api.keln.ai/");
        ProviderServiceCollectionExtensions.AddClient(services, KelnProvider.MessagesClient, "https://anthropic.keln.ai/");
        return services.AddProvider<KelnProvider>(KelnProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class KelnProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider, IDecisionsProvider
{
    internal const string Id = "keln";
    internal const string MessagesClient = "keln-messages";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, prefix: "v1/", defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true, messagesClient: MessagesClient, messagesApiKeyOnly: true, fixedAnthropicVersion: true,
        prepare: PrepareText);

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        ValidateTier(payload, normalize: false);
        if (payload.TryGetValue("n", out var n) && n.ValueKind != JsonValueKind.Null
            && (n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var count) || count is < 1 or > 8))
            throw new ProviderRequestException("Keln chat n must be between 1 and 8.");
        return payload;
    }

    private static void PrepareText(string path, Dictionary<string, JsonElement> payload)
    {
        ValidateTier(payload, normalize: true);
        if (path == "responses" && (payload.GetValueOrDefault("store").ValueKind == JsonValueKind.True
            || payload.GetValueOrDefault("background").ValueKind == JsonValueKind.True
            || payload.GetValueOrDefault("previous_response_id").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || payload.GetValueOrDefault("conversation").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || Array(payload.GetValueOrDefault("input")).Any(item => String(item, "type") == "item_reference")))
            throw new ProviderRequestException("Keln Responses is stateless; stored responses, background turns and item references are unsupported.", 422);
    }

    private static void ValidateTier(Dictionary<string, JsonElement> payload, bool normalize)
    {
        if (!payload.TryGetValue("service_tier", out var tier) || tier.ValueKind == JsonValueKind.Null) return;
        if (tier.ValueKind == JsonValueKind.String && tier.GetString() is "standard" or "lite") return;
        if (normalize && tier.ValueKind == JsonValueKind.String && tier.GetString() == "standard_only")
            payload["service_tier"] = JsonSerializer.SerializeToElement("standard");
        else throw new ProviderRequestException("Keln service_tier must be standard or lite.");
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await KeyedDecisions.SendSystemOneAsync(client, Id, ApiKey(), request, headers, ct);
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await KeyedDecisions.SendAsync(client, Id, ApiKey(), request, headers, ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var body = await FetchModelsAsync(key, ct);
        foreach (var row in Array(Property(body, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } model || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            var output = Property(row, "output_modalities");
            var tags = Array(Property(row, "input_modalities")).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray();
            yield return new() { Id = model, Name = String(row, "name") ?? model, OwnedBy = String(row, "owned_by") ?? "Keln",
                Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row),
                ContextWindow = Integer(row, "context_window") ?? Integer(row, "context_length"),
                MaxTokens = Integer(row, "max_output_tokens") ?? Integer(row, "max_tokens"), Tags = tags.Length > 0 ? tags : null,
                Type = output.ValueKind == JsonValueKind.Array && output.GetArrayLength() == 1 && output[0].ValueKind == JsonValueKind.String
                    && output[0].GetString() == "decisions" ? "decision" : "language" };
        }
    }

    private static int? Integer(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}
