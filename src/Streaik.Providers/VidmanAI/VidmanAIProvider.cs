using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.VidmanAI;

public static class VidmanAIProviderRegistration
{
    public static IServiceCollection AddVidmanAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VidmanAIProvider.Id, "https://api.vidman.ai/v1/");
        return services.AddProvider<VidmanAIProvider>(VidmanAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class VidmanAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : CompatibleChatProvider(clients, credentials, Id), IMessagesProvider, INativeChatOptionsProvider, IEmbeddingMetadataProvider
{
    internal const string Id = "vidmanai";
    private readonly TextEndpoints text = new(clients, credentials);

    private static Action<HttpRequestHeaders> KeyHeader(string key) => headers => headers.Add("x-api-key", key);
    protected override Action<HttpRequestHeaders> ChatAuth() => KeyHeader(ApiKey());
    protected override bool AcceptChatOptionEnvelopes => true;

    private static string? ErrorCode(JsonElement raw) => String(Property(raw, "detail"), "error") ?? String(Property(raw, "error"), "code");
    private static string? ErrorText(JsonElement raw) => String(Property(raw, "detail"), "message") ?? String(Property(raw, "error"), "message");

    private sealed class TextEndpoints(IHttpClientFactory clients, IProviderCredentials credentials)
        : BearerTextEndpoints(clients, credentials, Id, providerOptionsEnvelope: true, errorCode: ErrorCode)
    {
        protected override Action<HttpRequestHeaders> Auth() => outgoing =>
        {
            base.Auth()(outgoing);
            var key = outgoing.Authorization!.Parameter!;
            outgoing.Authorization = null;
            KeyHeader(key)(outgoing);
        };
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsDocument(request.Model) ? ExtractAsync(request, ct) : base.CompleteChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (IsDocument(request.Model)) yield return NativeTextTask.Completed(await ExtractAsync(request, ct));
        else await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        if (IsDocument(model) || IsAgent(model)) return "language";
        if (model is "vidman-transcribe" or "vidman-transcribe-lite") return "transcription";
        using var client = CreateClient();
        await foreach (var item in CatalogAsync(client, "models", ApiKey(), ct))
            if (String(item, "id") == model && Property(item, "is_active").ValueKind != JsonValueKind.False)
                return ModelType(item) is "speech" or "transcription" ? ModelType(item) : "language";
        return null;
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "embeddings", NativeOptionsPayload.Build(request, Id, Json),
            ChatAuth(), headers, Json, ct, ErrorText, ErrorCode);
        return (body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Missing Vidman embeddings."),
            body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    private static async IAsyncEnumerable<JsonElement> CatalogAsync(HttpClient client, string path, string key,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path + "?limit=100" + (cursor is null ? "" : "&after=" + Uri.EscapeDataString(cursor)));
            KeyHeader(key)(request.Headers);
            using var upstream = await NativeHttp.SendAsync(client, request, ct, ErrorText, ErrorCode);
            var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
            if (Property(raw, "data") is not { ValueKind: JsonValueKind.Array } data)
                throw new JsonException("Missing Vidman catalog data.");
            foreach (var item in data.EnumerateArray()) yield return item;
            cursor = Property(raw, "has_more").ValueKind == JsonValueKind.True
                ? String(raw, "last_id") ?? throw new JsonException("Missing Vidman catalog cursor.") : null;
            if (cursor is not null && (cursor.Length == 0 || !seen.Add(cursor))) throw new JsonException("Invalid Vidman catalog cursor.");
        } while (cursor is not null);
    }

    internal static string? ModelType(JsonElement item) => String(item, "type") switch
    {
        "chat" or "language" or "llm" => "language",
        "embedding" or "embeddings" => "embedding",
        "rerank" or "reranking" => "reranking",
        "document" or "document_intelligence" => "document",
        "speech" or "tts" => "speech",
        "transcription" or "stt" => "transcription",
        _ => null
    };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        using var client = CreateClient();
        var seen = new HashSet<(string, string)>();
        await foreach (var item in CatalogAsync(client, "models", key, ct))
        {
            if (String(item, "id") is not { Length: > 0 } id || ModelType(item) is not { } type
                || Property(item, "is_active").ValueKind == JsonValueKind.False || !seen.Add((id, type))) continue;
            var realtime = type == "transcription" && Property(item, "supports_realtime").ValueKind == JsonValueKind.True;
            yield return new()
            {
                Id = id, Name = String(item, "name") ?? id, Description = String(item, "description"),
                OwnedBy = String(item, "owned_by") ?? Id, Type = type == "document" ? "language" : type,
                Tags = realtime ? ["realtime"] : type == "speech" ? ["voice"] : null
            };
        }
        await foreach (var voice in CatalogAsync(client, "audio/voices", key, ct))
            if (String(voice, "id") is { Length: > 0 } id && seen.Add((id, "voice")))
                yield return new() { Id = id, Name = String(voice, "name") ?? id, Description = String(voice, "description"),
                    OwnedBy = Id, Type = "voice" };
        await foreach (var agent in CatalogAsync(client, "agents", key, ct))
            if (String(agent, "agent_id") is { } id && IsAgent(id) && Property(agent, "is_active").ValueKind == JsonValueKind.True
                && Property(agent, "published_version").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) && seen.Add((id, "agent")))
                yield return new() { Id = id, Name = String(agent, "name") ?? id, Description = String(agent, "description"),
                    OwnedBy = Id, Type = "language", Tags = ["agent"] };
    }

    internal static bool IsAgent(string model) => model.StartsWith("agt_", StringComparison.Ordinal) && model.Length is > 4 and <= 200
        && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}
