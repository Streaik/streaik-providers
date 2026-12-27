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

internal abstract partial class OpenCodeInferenceProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : CompatibleChatEmbeddingProvider(clients, credentials, id, "openai/v1/"), IResponsesProvider, IMessagesProvider, IDecisionsProvider, INativeChatOptionsProvider
{
    internal const string Origin = "https://opencode.ai";
    internal const string SessionHeader = "x-opencode-session";
    // Console recognizes the session identities of supported harnesses as well as its own header.
    private static readonly string[] SessionHeaders = [SessionHeader, "x-claude-code-session-id", "session-id", "session_id",
        "thread-id", "conversation_id", "x-session-affinity", "x-session-id"];
    internal static readonly string[] ForwardedHeaders = [.. SessionHeaders, "user-agent", "anthropic-version", "anthropic-beta"];

    internal static bool IsSessionHeader(string name) => SessionHeaders.Contains(name, StringComparer.OrdinalIgnoreCase);
    internal static bool IsSessionId(string? value) => value is { Length: > 0 and <= 256 }
        && value.All(ch => ch is > ' ' and < '\u007f' && ch != ',');

    private readonly BearerTextEndpoints text = new(clients, credentials, id, defaultAnthropicVersion: "2023-06-01",
        messagesPath: "anthropic/v1/messages", responsesPath: "openai/v1/responses", providerOptionsEnvelope: true,
        legacyMetadata: true);
    private Task<OpenCodeModel[]>? catalog;

    internal static void AddClient(IServiceCollection services, string id, string productPath)
        => ProviderServiceCollectionExtensions.AddClient(services, id, Origin + "/inference/" + productPath);

    protected override bool HasPublicCatalog => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    public bool UsesScopedChatOptions => true;

    internal static decimal? OpenCodeCost(JsonElement response)
        => ReportedProviderCost.Amount(Property(Property(response, "usage"), "cost"))
            ?? ReportedProviderCost.Amount(Property(Property(response, "usageMetadata"), "cost"));

    protected static string GeminiPath(string model, bool stream)
        => $"google/v1beta/models/{Uri.EscapeDataString(model)}:{(stream ? "streamGenerateContent" : "generateContent")}";

    protected static async IAsyncEnumerable<JsonElement> ReadOpenCodeEventsAsync(HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Gemini closes HTTP SSE normally after the final usage chunk; it does not send [DONE].
        await foreach (var (_, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]") yield break;
            using var document = JsonDocument.Parse(data);
            yield return document.RootElement.Clone();
        }
    }

    internal async Task<OpenCodeModel?> FindModelAsync(string model, CancellationToken ct)
        => (await CatalogAsync(ct)).FirstOrDefault(entry => entry.Model.Id == model);

    protected async Task<OpenCodeModel> RequireModelAsync(string model, string type, CancellationToken ct)
        => (await CatalogAsync(ct)).FirstOrDefault(entry => entry.Model.Id == model && entry.Model.Type == type) is { } entry ? entry
            : throw new ProviderRequestException($"Model '{model}' is not an available OpenCode {type} model.", 422);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var entry in await CatalogAsync(ct)) yield return entry.Model;
    }

    // The provider instance is scoped to the current request and credential. Never reuse a workspace's model list for another caller.
    private Task<OpenCodeModel[]> CatalogAsync(CancellationToken ct) => catalog ??= LoadCatalogAsync(ct);

    private async Task<OpenCodeModel[]> LoadCatalogAsync(CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        using var client = CreateClient();
        var response = await NativeHttp.GetAsync<JsonElement>(client, "v1/models", string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), ct);
        var rows = Property(response, "data");
        if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("OpenCode did not return a model list.");
        var prefix = ProviderId == OpenCodeGoProvider.Id ? "/inference/go/" : "/inference/";
        var result = new List<OpenCodeModel>();
        var seen = new HashSet<(string, string)>();
        foreach (var row in rows.EnumerateArray())
        {
            if (String(row, "id") is not { Length: > 0 } model) continue;
            var type = String(row, "type") switch
            {
                "chat" => "language",
                "embedding" => "embedding",
                "decision" => "decision",
                "image" or "video" or "speech" or "transcription" when ProviderId == OpenCodeConsoleProvider.Id => String(row, "type"),
                _ => null
            };
            if (type is null || Property(row, "api") is not { ValueKind: JsonValueKind.Object } api) continue;
            var endpoints = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var endpoint in api.EnumerateObject())
                if (String(endpoint.Value, "base_url") is { } url && url.StartsWith(Origin + prefix, StringComparison.Ordinal))
                {
                    // Catalog data selects only known contracts. It never becomes an arbitrary URL or authority.
                    var path = url[(Origin.Length + prefix.Length)..].TrimEnd('/');
                    if (path is "openai/v1" or "anthropic/v1" or "google/v1beta" or "systemone/v1" or "xai/v1"
                        or "minimax" or "minimax/v1" or "openrouter/api/v1") endpoints.TryAdd(endpoint.Name, path);
                }
            var entry = new OpenCodeModel(new Model
            {
                Id = model, Name = String(row, "name") ?? model, Description = String(row, "description"),
                OwnedBy = String(row, "owned_by") ?? ProviderId, Type = type, Created = ProviderModelJson.ReadCreated(row),
                ContextWindow = PositiveInt(Property(row, "limit"), "context"), MaxTokens = PositiveInt(Property(row, "limit"), "output"),
                Pricing = TokenPricing(row, type)
            }, endpoints, String(row, "recommended_api"), row);
            if (entry.SupportsType && seen.Add((model, type))) result.Add(entry);
        }
        return [.. result];
    }

    private static int? PositiveInt(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var count) && count > 0 ? count : null;

    private static ModelPricing? TokenPricing(JsonElement model, string type)
    {
        if (type is not ("language" or "decision" or "embedding")) return null;
        var textCost = Property(Property(model, "cost"), "text");
        var input = Property(textCost, "input");
        var output = Property(textCost, "output");
        var cache = Property(input, "cache");
        return Price(input, "price") is { } inputPrice && Price(output, "price") is { } outputPrice
            ? new() { Input = inputPrice, Output = outputPrice, InputCacheRead = Price(cache, "read"), InputCacheWrite = Price(cache, "write") }
            : null;

        static decimal? Price(JsonElement value, string name)
            => Property(value, name) is { ValueKind: JsonValueKind.Number } price && price.TryGetDecimal(out var amount) && amount >= 0
                ? amount / 1_000_000m : null;
    }

    internal sealed record OpenCodeModel(Model Model, Dictionary<string, string> Endpoints, string? RecommendedApi, JsonElement Native)
    {
        internal string? ChatApi => RecommendedApi is "chat-completions" or "responses" or "messages" or "generate-content" && Endpoints.ContainsKey(RecommendedApi)
            ? RecommendedApi : new[] { "generate-content", "chat-completions", "responses", "messages" }.FirstOrDefault(Endpoints.ContainsKey);

        internal bool SupportsType => Model.Type switch
        {
            "language" => ChatApi is not null,
            "embedding" => Has("embeddings", "openai/v1"),
            "decision" => Has("systemone", "systemone/v1"),
            "image" => Endpoints.GetValueOrDefault("images") is "openai/v1" or "xai/v1" or "minimax/v1" or "openrouter/api/v1" or "google/v1beta"
                || Has("generate-content", "google/v1beta"),
            "video" => Endpoints.GetValueOrDefault("videos") is "xai/v1" or "minimax" or "openrouter/api/v1" or "google/v1beta",
            "speech" => Has("speech", "openai/v1"),
            "transcription" => Has("transcriptions", "openai/v1"),
            _ => false
        };

        internal bool Has(string api, string path) => Endpoints.GetValueOrDefault(api) == path;
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, ProviderId, Json, stream, mediaOptions: true, legacyMetadata: true);
        if (stream)
        {
            var options = body.TryGetValue("stream_options", out var supplied) && supplied.ValueKind == JsonValueKind.Object
                ? supplied.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : new Dictionary<string, JsonElement>();
            options["include_usage"] = JsonSerializer.SerializeToElement(true);
            body["stream_options"] = JsonSerializer.SerializeToElement(options, Json);
        }
        return body;
    }

    protected override async Task<string> RouteChatAsync(ChatCompletionOptions request, Dictionary<string, JsonElement> payload, CancellationToken ct)
    {
        await RequireTextAsync(request.Model, "chat-completions", "openai/v1", ct);
        return "openai/v1/chat/completions";
    }

    protected override async Task<(JsonElement Body, Dictionary<string, string?> Headers)> SendEmbeddingAsync(HttpClient client,
        Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireModelAsync(body["model"].GetString()!, "embedding", ct);
        return await base.SendEmbeddingAsync(client, body, headers, ct);
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireTextAsync(request.Model, "responses", "openai/v1", ct);
        return await text.CreateResponseAsync(request, headers, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        await RequireTextAsync(request.Model, "responses", "openai/v1", ct);
        await foreach (var item in text.StreamResponseAsync(request, headers, ct)) yield return item;
    }

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireTextAsync(request.Model, "messages", "anthropic/v1", ct);
        return await text.CreateMessageAsync(request, headers, ct);
    }

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        await RequireTextAsync(request.Model, "messages", "anthropic/v1", ct);
        await foreach (var item in text.StreamMessageAsync(request, headers, ct)) yield return item;
    }

    private async Task RequireTextAsync(string? model, string api, string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model)) throw new ProviderRequestException("'model' is required.");
        if (!(await RequireModelAsync(model, "language", ct)).Has(api, path))
            throw new ProviderRequestException($"The selected OpenCode model does not expose the {api} API.", 422);
    }
}
