using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// These compatible routers do not offer embeddings. Keep discovery scoped to the current credentials.
internal abstract partial class TextRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : CompatibleChatProvider(clients, credentials, id), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider
{
    internal sealed record Offering(bool Chat, bool Responses, bool Messages, bool Completions = false,
        bool Image = false, bool Speech = false, bool Transcription = false, bool Translation = false, bool Decision = false)
    {
        internal bool LegacyOnly => Completions && !Chat && !Responses && !Messages;
        internal IEnumerable<string> Types()
        {
            if (Chat || Responses || Messages || Completions) yield return "language";
            if (Image) yield return "image";
            if (Speech) yield return "speech";
            if (Transcription || Translation) yield return "transcription";
            if (Decision) yield return "decision";
        }
    }

    private JsonElement? catalog;
    protected abstract Offering Describe(JsonElement row);
    protected virtual JsonElement Facts(JsonElement row) => row;
    protected static HashSet<string> Strings(JsonElement row, string name) => Array(Property(row, name))
        .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
    protected static string? ErrorCode(JsonElement raw) => String(Property(raw, "error"), "code");
    private static int? Count(JsonElement row, string name) => Property(row, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var n) && n >= 0 ? n : null;

    private async Task<IEnumerable<JsonElement>> RowsAsync(CancellationToken ct)
    {
        if (catalog is null)
        {
            using var client = CreateClient();
            catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", HasPublicCatalog ? _ => { } : ChatAuth(), ct);
        }
        return Array(Property(catalog.Value, "data")).Where(IsModelAvailable);
    }

    internal virtual async Task<Offering> ResolveAsync(string model, CancellationToken ct)
    {
        foreach (var row in await RowsAsync(ct))
            if (String(row, "id") == model) return Describe(row);
        throw new ProviderRequestException($"Model unavailable from {ProviderId}.", 404);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (!HasPublicCatalog && string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<(string, string)>();
        foreach (var row in await RowsAsync(ct))
        {
            if (String(row, "id") is not { Length: > 0 } model) continue;
            var facts = Facts(row);
            var offer = Describe(row);
            foreach (var type in offer.Types())
                if (seen.Add((model, type))) yield return new Model
                {
                    Id = model, OwnedBy = ProviderId, Type = type, Name = String(facts, "display_name") ?? String(row, "name") ?? model,
                    Created = ProviderModelJson.ReadCreated(row), Description = ReadModelDescription(row),
                    MaxTokens = Count(facts, "max_output_tokens"), ContextWindow = Count(facts, "context_window_tokens") ?? ReadContextWindow(row),
                    Tags = type == "transcription" && offer.Translation ? ["translate"] : null,
                    Pricing = type is "language" or "image" or "decision" ? Pricing(row) : null
                };
        }
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => PostAsync<ChatCompletionOptions, ChatCompletion>("chat/completions", request, headers, Json, ct);
    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync<ChatCompletionOptions, ChatCompletionUpdate>("chat/completions", request, headers, Json, ct);
    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => PostAsync<ResponseRequest, ResponseResult>("responses", request, headers, ResponseJson.Default, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync<ResponseRequest, ResponseStreamPart>("responses", request, headers, ResponseJson.Default, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => PostAsync<MessagesRequest, MessagesResponse>("messages", request, headers, MessagesJson.Default, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync<MessagesRequest, MessageStreamPart>("messages", request, headers, MessagesJson.Default, ct);

    private static readonly HashSet<string> ChatOverrides = ["reasoning_effort", "modalities", "stream_options"];
    private async Task<HttpRequestMessage> RequestAsync<T>(string path, T request, IReadOnlyDictionary<string, string> headers,
        JsonSerializerOptions json, bool stream, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, ProviderId, json, stream, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: path == "chat/completions" ? ChatOverrides : null);
        if (path == "responses" && this is PowerspringProvider or HackrouterProvider &&
            (body.GetValueOrDefault("background").ValueKind == JsonValueKind.True || body.GetValueOrDefault("store").ValueKind == JsonValueKind.True
            || new[] { "previous_response_id", "conversation", "prompt" }.Any(k => body.GetValueOrDefault(k).ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))))
            throw new ProviderRequestException("This Responses endpoint is stateless. Send the full input.", 422);
        if (path == "chat/completions" && this is HopscotchLabsProvider && request is ChatCompletionOptions chat
            && (body.ContainsKey("prompt") || (await ResolveAsync(chat.Model, ct)).LegacyOnly))
        {
            path = "completions";
            HopscotchLabsProvider.PrepareCompletion(body);
        }
        return NativeHttp.Post(path, body, ChatAuth(), headers, json, stream ? "text/event-stream" : "application/json");
    }

    private async Task<TResult> PostAsync<T, TResult>(string path, T request, IReadOnlyDictionary<string, string> headers,
        JsonSerializerOptions json, CancellationToken ct)
    {
        using var client = CreateClient();
        using var message = await RequestAsync(path, request, headers, json, false, ct);
        var legacy = message.RequestUri?.OriginalString == "completions";
        using var response = await NativeHttp.SendAsync(client, message, ct, errorCode: ErrorCode);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (legacy) raw = HopscotchLabsProvider.FromCompletion(raw, false);
        var receipt = await ReceiptAsync(response, ct);
        return Enrich(raw, receipt, path).Deserialize<TResult>(json) ?? throw new JsonException("Missing inference response.");
    }

    private async IAsyncEnumerable<TPart> StreamAsync<T, TPart>(string path, T request, IReadOnlyDictionary<string, string> headers,
        JsonSerializerOptions json, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        using var message = await RequestAsync(path, request, headers, json, true, ct);
        var legacy = message.RequestUri?.OriginalString == "completions";
        using var response = await NativeHttp.SendAsync(client, message, ct, errorCode: ErrorCode);
        JsonElement pending = default, counts = default, last = default;
        bool done = false;
        // Only defer the terminal event/usage chunk. The usage comment may follow response.completed.
        await foreach (var frame in NativeHttp.ReadSseFramesAsync(response, ct, observeComment: Observe))
        {
            if (frame.Data == "[DONE]") { done = true; break; }
            var raw = JsonSerializer.Deserialize<JsonElement>(frame.Data);
            var type = String(raw, "type");
            if (type is "error" or "response.failed" || Property(raw, "error").ValueKind == JsonValueKind.Object)
            {
                yield return Parse(raw);
                yield break;
            }
            if (legacy) raw = HopscotchLabsProvider.FromCompletion(raw, true);
            if (pending.ValueKind != JsonValueKind.Undefined) yield return Parse(pending);
            pending = default;
            if (type is "response.completed" or "response.incomplete" or "message_stop")
            {
                pending = raw;
                done = true;
                if (this is not HopscotchLabsProvider || type == "message_stop") break;
                continue;
            }
            if (path == "chat/completions")
            {
                last = raw;
                if (Property(raw, "usage").ValueKind == JsonValueKind.Object &&
                    Array(Property(raw, "choices")).All(choice => String(choice, "finish_reason") is not null))
                { pending = raw; continue; }
            }
            if (type == "message_delta" && this is PowerspringProvider) counts = Property(raw, "usage");
            yield return Parse(raw);
        }
        if (!done) throw new IOException("The upstream did not send a terminal event.");
        var receipt = await ReceiptAsync(response, ct, counts);
        if (pending.ValueKind == JsonValueKind.Undefined && path == "chat/completions" && last.ValueKind == JsonValueKind.Object
            && (receipt.Cost.HasValue || receipt.Counts.ValueKind == JsonValueKind.Object))
            pending = JsonSerializer.SerializeToElement(new { id = String(last, "id"), model = String(last, "model"),
                created = Count(last, "created"), choices = System.Array.Empty<object>() }, Json);
        if (pending.ValueKind == JsonValueKind.Object)
        {
            if (path == "responses" && Property(pending, "response") is { ValueKind: JsonValueKind.Object } result)
            {
                var part = JsonObject.Create(pending)!;
                part["response"] = Copy(Enrich(result, receipt, path));
                yield return part.Deserialize<TPart>(json)!;
            }
            else yield return Parse(Enrich(pending, receipt, path));
        }

        TPart Parse(JsonElement raw) => raw.Deserialize<TPart>(json) ?? throw new JsonException("Missing stream event.");
        void Observe(string line)
        {
            const string prefix = "x-hopscotch-usage ";
            if (this is not HopscotchLabsProvider || !line.StartsWith(prefix, StringComparison.Ordinal)) return;
            try
            {
                var value = JsonSerializer.Deserialize<JsonElement>(line.AsSpan(prefix.Length));
                if (Count(value, "v") == 1 && Property(value, "reported").ValueKind == JsonValueKind.True) counts = value;
            }
            catch (JsonException) { /* Optional evidence must not invalidate an otherwise complete response. */ }
        }
    }
}
