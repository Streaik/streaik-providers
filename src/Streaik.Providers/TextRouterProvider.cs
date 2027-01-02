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

// Only register the other two native protocols for routers that expose them.
internal abstract class TextRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : RouterChatTransport(clients, credentials, id), IResponsesProvider, IMessagesProvider;

internal abstract partial class RouterChatTransport(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : CompatibleChatProvider(clients, credentials, id), INativeChatOptionsProvider
{
    internal sealed record Offering(bool Chat, bool Responses, bool Messages, bool Completions = false,
        bool Image = false, bool Speech = false, bool Transcription = false, bool Translation = false, bool Decision = false,
        bool Embedding = false, bool Video = false)
    {
        internal bool LegacyOnly => Completions && !Chat && !Responses && !Messages;
        internal IEnumerable<string> Types()
        {
            if (Chat || Responses || Messages || Completions) yield return "language";
            if (Image) yield return "image";
            if (Speech) yield return "speech";
            if (Transcription || Translation) yield return "transcription";
            if (Video) yield return "video";
            if (Decision) yield return "decision";
            if (Embedding) yield return "embedding";
        }
    }

    private JsonElement? catalog;
    protected abstract Offering Describe(JsonElement row);
    protected virtual JsonElement Facts(JsonElement row) => row;
    protected static HashSet<string> Strings(JsonElement row, string name) => Array(Property(row, name))
        .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
    protected static string? ErrorCode(JsonElement raw) => String(Property(raw, "error"), "code");
    protected static int? Count(JsonElement row, string name) => Property(row, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var n) && n >= 0 ? n : null;

    protected virtual IEnumerable<string> ModelIds(JsonElement row, string model) => [model];
    protected static string ModelPath(string model)
    {
        var segments = model.Split('/');
        if (segments.Any(segment => segment is "" or "." or "..")) throw new ProviderRequestException("Invalid model ID.");
        return "models/" + string.Join("/", segments.Select(Uri.EscapeDataString));
    }
    protected virtual bool SupportsCompletions => this is HopscotchLabsProvider;
    protected virtual bool RequestStreamUsage => false;
    protected virtual bool AnonymousDiscovery => HasPublicCatalog;
    protected virtual void ValidateEnvelope(JsonElement raw) { }
    private async Task<IEnumerable<JsonElement>> RowsAsync(CancellationToken ct)
    {
        if (catalog is null)
        {
            using var client = CreateClient();
            var result = await NativeHttp.GetAsync<JsonElement>(client, "models", AnonymousDiscovery ? _ => { } : ChatAuth(), ct);
            ValidateEnvelope(result);
            catalog = result;
        }
        return Array(Property(catalog.Value, "data")).Where(IsModelAvailable);
    }

    internal virtual async Task<Offering> ResolveAsync(string model, CancellationToken ct)
    {
        foreach (var row in await RowsAsync(ct))
            if (String(row, "id") is { } primary && ModelIds(row, primary).Contains(model, StringComparer.Ordinal)) return Describe(row);
        return await ResolveUnlistedAsync(model, ct);
    }

    protected virtual Task<Offering> ResolveUnlistedAsync(string model, CancellationToken ct)
        => throw new ProviderRequestException($"Model unavailable from {ProviderId}.", 404);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (!HasPublicCatalog && string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<(string, string)>();
        foreach (var row in await RowsAsync(ct))
        {
            if (String(row, "id") is not { Length: > 0 } primary) continue;
            var facts = Facts(row);
            var offer = Describe(row);
            foreach (var model in ModelIds(row, primary))
            foreach (var type in offer.Types())
                if (seen.Add((model, type))) yield return new Model
                {
                    Id = model, OwnedBy = ProviderId, Type = type, Name = String(facts, "display_name") ?? String(row, "name") ?? model,
                    Created = ProviderModelJson.ReadCreated(row), Description = ReadModelDescription(row),
                    MaxTokens = ReadMaxTokens(facts), ContextWindow = Count(facts, "context_window_tokens") ?? ReadContextWindow(row),
                    Tags = type == "transcription" && offer.Translation ? ["translate"] : null,
                    Pricing = type is "language" or "image" or "decision" ? Pricing(row) : null
                };
        }
    }

    protected override int? ReadMaxTokens(JsonElement model) => Count(model, "max_output_tokens");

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
        if (path == "responses" && this is StatelessTextRouterProvider)
            StatelessTextRouterProvider.PrepareResponse(body);
        if (path == "responses" && this is PowerspringProvider or HackrouterProvider or SoniloProvider &&
            (body.GetValueOrDefault("background").ValueKind == JsonValueKind.True || body.GetValueOrDefault("store").ValueKind == JsonValueKind.True
            || new[] { "previous_response_id", "conversation", "prompt" }.Any(k => body.GetValueOrDefault(k).ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))))
            throw new ProviderRequestException("This Responses endpoint is stateless. Send the full input.", 422);
        if (this is SoniloProvider)
        {
            if (body.GetValueOrDefault("store").ValueKind == JsonValueKind.False) body.Remove("store");
            if (body.GetValueOrDefault("background").ValueKind == JsonValueKind.False) body.Remove("background");
        }
        if (path == "chat/completions" && stream && RequestStreamUsage)
        {
            var options = body.GetValueOrDefault("stream_options");
            if (options.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object)
            {
                var fields = options.ValueKind == JsonValueKind.Object ? JsonObject.Create(options)! : new JsonObject();
                fields.TryAdd("include_usage", true);
                body["stream_options"] = JsonSerializer.SerializeToElement(fields);
            }
        }
        if (path == "chat/completions" && SupportsCompletions && request is ChatCompletionOptions chat
            && (body.ContainsKey("prompt") || this is TextRouterProvider && (await ResolveAsync(chat.Model, ct)).LegacyOnly))
        {
            path = "completions";
            HopscotchLabsProvider.PrepareCompletion(body);
            if (this is ViaProvider)
            {
                if (stream || body["prompt"].ValueKind != JsonValueKind.String)
                    throw new ProviderRequestException("VIA text completions require a non-streaming string prompt.", 422);
                body.Remove("stream");
            }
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
        ValidateEnvelope(raw);
        if (legacy) raw = HopscotchLabsProvider.FromCompletion(raw, false);
        var receipt = await TextReceiptAsync(response, raw, path, false, default, ct);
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
            var raw = TrustedMetadata(JsonSerializer.Deserialize<JsonElement>(frame.Data));
            ValidateEnvelope(raw);
            var type = String(raw, "type");
            if (frame.Event == "error" && type != "error" && Property(raw, "error").ValueKind != JsonValueKind.Object)
                throw new IOException("Upstream stream terminated with an error.");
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
                if (this is not ViaProvider && (this is not HopscotchLabsProvider || type == "message_stop")) break;
                continue;
            }
            if (path == "chat/completions")
            {
                last = raw;
                if (Property(raw, "usage").ValueKind == JsonValueKind.Object &&
                    Array(Property(raw, "choices")).All(choice => String(choice, "finish_reason") is not null))
                { pending = raw; continue; }
            }
            if (type == "message_delta" && MessageReceipt(raw) is { ValueKind: JsonValueKind.Object } delta) counts = delta;
            yield return Parse(raw);
        }
        if (!done) throw new IOException("The upstream did not send a terminal event.");
        var receipt = await TextReceiptAsync(response, pending, path, true, counts, ct);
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
            if (this is ViaProvider && line.StartsWith(ViaProvider.CostComment, StringComparison.Ordinal))
            {
                counts = JsonSerializer.SerializeToElement(line[ViaProvider.CostComment.Length..]);
                return;
            }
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
