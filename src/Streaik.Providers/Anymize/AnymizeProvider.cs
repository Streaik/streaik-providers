using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Anymize;

public static class AnymizeProviderRegistration
{
    public static IServiceCollection AddAnymize(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AnymizeProvider.Id, "https://app.anymize.ai/");
        return services.AddProvider<AnymizeProvider>(AnymizeProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class AnymizeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "api/v1/llm/"), IResponsesProvider, IMessagesProvider
{
    internal const string Id = "anymize";
    private const string ResearchModel = "waterfall-2.0";
    private const string DefaultEmbedding = "embedding";
    private static readonly string[] AssetFields = ["knowledge_base_ids", "skill_ids", "connector_ids"];
    private static readonly string[] AssetFamilies = ["knowledge_bases", "skills", "connectors"];
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, prefix: "api/v1/", responsesPath: "llm/responses",
        defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        EnsureNativeTextOptions(request.AdditionalProperties);
        return text.CreateResponseAsync(request, headers, ct);
    }
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        EnsureNativeTextOptions(request.AdditionalProperties);
        return text.StreamResponseAsync(request, headers, ct);
    }
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        EnsureNativeTextOptions(request.AdditionalProperties);
        return text.CreateMessageAsync(request, headers, ct);
    }
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        EnsureNativeTextOptions(request.AdditionalProperties);
        return text.StreamMessageAsync(request, headers, ct);
    }

    private static void EnsureNativeTextOptions(Dictionary<string, JsonElement>? fields)
    {
        if (fields is not null && (HasRoutingFields(JsonSerializer.SerializeToElement(fields))
            || HasRoutingFields(fields.GetValueOrDefault(Id)) || HasRoutingFields(Property(fields.GetValueOrDefault("providerOptions"), Id))))
            throw new ProviderRequestException("Use Chat Completions to select the anymize anonymous or Ready Agent endpoint.", 422);

        static bool HasRoutingFields(JsonElement options) => Property(options, "anonymous").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False)
            || AssetFields.Any(name => Property(options, name).ValueKind != JsonValueKind.Undefined);
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        if (request.Model == DefaultEmbedding) body.Remove("model"); // The native API has an unnamed default.
        return body;
    }

    protected override async Task<string> RouteChatAsync(ChatCompletionOptions request, Dictionary<string, JsonElement> payload, CancellationToken ct)
    {
        var anonymous = payload.Remove("anonymous", out var flag) && ReadSwitch(flag, "anonymous");
        if (!IsAgent(request.Model))
        {
            if (AssetFields.Any(payload.ContainsKey)) throw new ProviderRequestException("Select an anymize Ready Agent to use assets.");
            return anonymous ? "api/v1/llm-anonymous/chat/completions" : CompatiblePath("chat/completions");
        }

        var research = request.Model == "connected-research";
        if (anonymous) throw new ProviderRequestException("Anonymous chat and Ready Agents are separate endpoints.");
        if (payload.TryGetValue("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() == 0)
            payload.Remove("tools"); // The shared Chat DTO serializes an empty tools list even when the caller supplied none.
        if (payload.Keys.Any(key => key is "tools" or "tool_choice" or "functions" or "function_call")
            || payload.TryGetValue("n", out var n) && (!n.TryGetInt32(out var count) || count != 1))
            throw new ProviderRequestException("anymize Ready Agents orchestrate their own tools and only support n=1.");
        var model = payload.Remove("agent_model", out var selected)
            ? selected.ValueKind == JsonValueKind.String ? selected.GetString() : null : research ? ResearchModel : null;
        if (string.IsNullOrWhiteSpace(model) || IsAgent(model) || research && model != ResearchModel)
            throw new ProviderRequestException(research ? $"Connected Research requires {ResearchModel}." : "Select an anymize catalog model with agent_model.");
        payload["model"] = JsonSerializer.SerializeToElement(model);

        var selections = AssetFields.Select((field, index) => ReadSelection(payload, field, required: index == (research ? 2 : 0))).ToArray();
        if (!research && selections[2].Count != 0) throw new ProviderRequestException("Only Connected Research accepts connector_ids.");
        await ValidateAssetsAsync(selections, ct);
        return $"api/v1/agents/{request.Model}/chat/completions";
    }

    internal static bool IsAgent(string model) => model is "rag" or "connected-research";

    private static HashSet<string> ReadSelection(Dictionary<string, JsonElement> body, string field, bool required)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (body.TryGetValue(field, out var value))
        {
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 8)
                throw new ProviderRequestException($"{field} must be an array of up to eight IDs.");
            foreach (var item in value.EnumerateArray())
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 256 } id
                    || string.IsNullOrWhiteSpace(id) || !result.Add(id))
                    throw new ProviderRequestException($"{field} must contain unique nonempty IDs.");
        }
        if (required && result.Count == 0) throw new ProviderRequestException($"Select at least one asset in {field}.");
        if (result.Count == 0) body.Remove(field);
        return result;
    }

    private async Task ValidateAssetsAsync(HashSet<string>[] remaining, CancellationToken ct)
    {
        const int limit = 100;
        using var client = CreateClient();
        var auth = ChatAuth();
        for (var offset = 0; offset < 100_000; offset += limit)
        {
            var page = await NativeHttp.GetAsync<JsonElement>(client, $"api/v1/agents/assets?offset={offset}&limit={limit}", auth, ct);
            for (var index = 0; index < remaining.Length; index++)
            {
                if (remaining[index].Count == 0) continue;
                var family = Property(page, AssetFamilies[index]);
                var items = family.ValueKind == JsonValueKind.Array ? family : Property(family, "data");
                if (items.ValueKind == JsonValueKind.Undefined) items = Property(family, "items");
                foreach (var item in Array(items))
                {
                    var reference = item.ValueKind == JsonValueKind.String ? item.GetString()
                        : index == 2 ? String(item, "ref") ?? String(item, "connector_ref") ?? String(item, "connector_id") ?? String(item, "id")
                        : String(item, "id") ?? String(item, AssetFields[index][..^1]);
                    if (reference is not null) remaining[index].Remove(reference);
                }
                if (remaining[index].Count != 0 && Property(family, "has_more").ValueKind != JsonValueKind.True
                    && Property(Property(page, "has_more"), AssetFamilies[index]).ValueKind != JsonValueKind.True
                    && Property(page, "has_more").ValueKind != JsonValueKind.True)
                    throw new ProviderRequestException($"One or more selected {AssetFields[index]} are not available.");
            }
            if (remaining.All(ids => ids.Count == 0)) return;
        }
        throw new ProviderRequestException("The anymize asset catalog pagination limit was exceeded.", 502);
    }

    private static bool ReadSwitch(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
        _ => throw new ProviderRequestException($"{name} must be a boolean.")
    };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<(string Id, string Type)>();
        var hasEmbedding = false;
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Id == "waterfall-1.0" || IsAgent(model.Id)) continue;
            if (model.Id == "klartext") model.Type = "transcription";
            if (model.Type == "embeddings") model.Type = "embedding";
            if (!seen.Add((model.Id, model.Type))) continue;
            hasEmbedding |= model.Type == "embedding";
            yield return model;
        }
        if (!hasEmbedding) yield return new() { Id = DefaultEmbedding, Name = "anymize embeddings", OwnedBy = Id, Type = "embedding", ContextWindow = 32000 };
        if (seen.Add(("klartext", "transcription"))) yield return new() { Id = "klartext", Name = "Klartext", OwnedBy = Id, Type = "transcription" };
        yield return new() { Id = "rag", Name = "RAG Agent", OwnedBy = Id, Type = "language", Tags = ["agent"] };
        yield return new() { Id = "connected-research", Name = "Connected Research", OwnedBy = Id, Type = "language", Tags = ["agent"] };
    }
}
