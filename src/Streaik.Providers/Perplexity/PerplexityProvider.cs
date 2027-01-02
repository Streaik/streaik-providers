using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PerplexityRegistration
{
    public static IServiceCollection AddPerplexity(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, PerplexityProvider.Id, "https://api.perplexity.ai/");
        return services.AddProvider<PerplexityProvider>(PerplexityProvider.Id, "anthropic-beta");
    }
}

internal sealed partial class PerplexityProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : IModelListingProvider, IChatCompletionsProvider, IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider,
        IEmbeddingMetadataProvider, IDecisionsProvider, IImageModelRoutingProvider
{
    internal const string Id = "perplexity", Agent = "agent/", Orchestrator = "orchestrator/";
    private const string OrchestratorApi = "orchestrator/v1/", Auto = "perplexity/auto";
    private const string AgentPath = "v1/agent", ChatPath = OrchestratorApi + "chat/completions", MessagesPath = OrchestratorApi + "messages";
    internal static bool IsAgent(string? model) => model?.StartsWith(Agent, StringComparison.Ordinal) == true;
    internal static bool IsOperation(string? model) => model is "search" or "context";
    internal static bool ResponsesOnly(string? model) => IsAgent(model) || IsOperation(model);
    private static string Upstream(string model) => IsAgent(model) ? model[Agent.Length..]
        : model.StartsWith(Orchestrator, StringComparison.Ordinal) ? model[Orchestrator.Length..] : model;

    private Action<HttpRequestHeaders> Auth()
    {
        var key = RequiredKey(credentials, Id);
        return headers => headers.Authorization = new("Bearer", key);
    }

    private async Task<JsonElement> SendAsync(string path, object payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        if (path == VideoPath) client.Timeout = Timeout.InfiniteTimeSpan; // Generation has a cancellable 15-minute deadline.
        using var request = NativeHttp.Post(path, payload, Auth(), headers, Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private async IAsyncEnumerable<(string? Event, string Data)> FramesAsync(string path, object payload,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        if (path == VideoPath) client.Timeout = Timeout.InfiniteTimeSpan;
        using var request = NativeHttp.Post(path, payload, Auth(), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, request, ct);
        await foreach (var frame in NativeHttp.ReadNamedSseAsync(response, ct)) yield return frame;
    }

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        var feeds = await Task.WhenAll(TryModelsAsync(false, ct), TryModelsAsync(true, ct));
        if (feeds.All(feed => feed is null)) yield break;
        foreach (var feed in feeds)
            foreach (var model in feed ?? []) yield return model;
        await foreach (var model in StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct))
            if (model.Id != Orchestrator + Auto || feeds[0] is not null) yield return model;
    }

    internal async Task<ModelPricing?> RatesAsync(string requested, string? served, CancellationToken ct)
    {
        var agent = IsAgent(requested);
        var actual = Upstream(served ?? requested);
        return (await TryModelsAsync(agent, ct))?.FirstOrDefault(model => Upstream(model.Id) == actual)?.Pricing;
    }

    private async Task<Model[]?> TryModelsAsync(bool agent, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        // Keep account-specific discovery separate; only cache successful feeds.
        var cacheKey = (Id, agent, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        try
        {
            return await cache.GetOrCreateAsync(cacheKey, async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
                using var client = clients.CreateClient(Id);
                using var request = new HttpRequestMessage(HttpMethod.Get, agent ? "v1/models" : OrchestratorApi + "models");
                Auth()(request.Headers);
                using var response = await NativeHttp.SendAsync(client, request, ct);
                var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
                if (Property(body, "data") is not { ValueKind: JsonValueKind.Array } data)
                    throw new JsonException("Missing Perplexity model catalog.");
                return Array(data).Where(row => String(row, "id") is { Length: > 0 } id && id != Auto && id != "openai/gpt-image-2")
                    .Select(row => Describe(row, agent)).DistinctBy(model => model.Id).ToArray();
            });
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        { return null; }
    }

    private static Model Describe(JsonElement row, bool agent)
    {
        var id = String(row, "id")!;
        var type = !agent && ImageModel(id) ? "image" : !agent && VideoModel(id) ? "video" : "language";
        var pricing = Property(row, "pricing");
        return new Model
        {
            Id = (agent ? Agent : Orchestrator) + id, Name = id[(id.LastIndexOf('/') + 1)..],
            OwnedBy = String(row, "owned_by") ?? Id, Type = type, Created = ProviderModelJson.ReadCreated(row),
            Tags = agent ? ["agent"] : type == "video" ? ["video"] : [],
            Pricing = id == "bytedance/seedream-5" || type == "video" ? null
                : String(pricing, "unit") == "usd_per_1m_tokens" && Money(pricing, "input") is { } input && Money(pricing, "output") is { } output
                    ? new() { Input = input / 1_000_000m, Output = output / 1_000_000m, InputCacheRead = Money(pricing, "cache_read") / 1_000_000m,
                        InputCacheWrite = Money(pricing, "cache_write") / 1_000_000m } : null
        };
    }

    private static bool ImageModel(string id) => id is "bytedance/seedream-5" or "openai/gpt-image-2"
        or "openai/gpt-image-2.5-flare" or "openai/gpt-image-2.5-sunburst" or "openai/gpt-image-2.6-flare" or "openai/gpt-image-2.6-sunburst"
        or "google/nano-banana-2.1" or "google/nano-banana-3";
    internal static bool VideoModel(string model) => Upstream(model) is "bytedance/seedance-2-5" or "bytedance/seedance-2-6";
    private static decimal? Money(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetDecimal(out var result) && result >= 0 ? result : null;

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Read<ChatCompletion>(await SendAsync(ChatPath, ChatBody(request, false), headers, ct), Json);

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var (_, data) in FramesAsync(ChatPath, ChatBody(request, true), headers, ct))
        {
            if (data == "[DONE]") yield break;
            var frame = Frame(data);
            if (HasError(frame) || Array(Property(frame, "choices")).Any(choice => String(choice, "finish_reason") == "error"))
                throw StreamFailure(frame);
            yield return Read<ChatCompletionUpdate>(frame, Json);
        }
        throw new IOException("Perplexity Chat Completions ended without its terminal marker.");
    }

    private static Dictionary<string, JsonElement> ChatBody(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        body["model"] = Value(Upstream(request.Model));
        if (stream) body["stream_options"] = Value(new { include_usage = true });
        else body.Remove("stream_options");
        if (Property(Value(body), "messages") is { ValueKind: JsonValueKind.Array } messages)
        {
            var normalized = JsonNode.Parse(messages.GetRawText())!.AsArray();
            foreach (var message in normalized.OfType<JsonObject>())
                if ((string?)message["role"] is "system" or "developer" or "user" or "assistant") message.Remove("name");
            body["messages"] = Value(normalized);
        }
        return body;
    }

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Read<MessagesResponse>(await SendAsync(MessagesPath, MessageBody(request, false), headers, ct), MessagesJson.Default);

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var (name, data) in FramesAsync(MessagesPath, MessageBody(request, true), headers, ct))
        {
            var frame = Frame(data);
            var type = String(frame, "type") ?? name;
            if (type == "ping") continue;
            if (type == "error" || HasError(frame)) throw StreamFailure(frame);
            yield return Read<MessageStreamPart>(frame, MessagesJson.Default);
            if (type == "message_stop") yield break;
        }
        throw new IOException("Perplexity Messages ended without message_stop.");
    }

    private static Dictionary<string, JsonElement> MessageBody(MessagesRequest request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, MessagesJson.Default, stream, mediaOptions: true, legacyMetadata: true);
        body["model"] = Value(Upstream(request.Model));
        return body;
    }

    private static T Read<T>(JsonElement raw, JsonSerializerOptions options) => raw.Deserialize<T>(options) ?? throw new JsonException("Missing Perplexity response.");
    private static JsonElement Value<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static Dictionary<string, JsonElement> Fields(JsonElement value) => value.ValueKind == JsonValueKind.Object
        ? value.Deserialize<Dictionary<string, JsonElement>>(Json)! : new(StringComparer.Ordinal);
    private static JsonElement Frame(string data) => JsonSerializer.Deserialize<JsonElement>(data);
    private static bool HasError(JsonElement value) => Property(value, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    private IOException StreamFailure(JsonElement frame) => new(ProviderErrorText.Sanitize(ProviderErrorText.FromJson(frame),
        [RequiredKey(credentials, Id)]) ?? "Perplexity reported a stream failure.");
}
