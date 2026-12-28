using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.HarnessRouter;

public static class HarnessRouterRegistration
{
    public static IServiceCollection AddHarnessRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HarnessRouterProvider.Id, "https://api.harnessrouter.ai/");
        return services.AddProvider<HarnessRouterProvider>(HarnessRouterProvider.Id, "Idempotency-Key");
    }
}

internal sealed class HarnessRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "harnessrouter";
    internal const string SessionTool = "create_harnessrouter_session";
    internal const string ReceiptPrefix = "harnessrouter-create-session-";
    private const string Idempotency = "Idempotency-Key";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "model_id", "stream", "input", "harness", "harness_id", "backend_model", "raw", "events",
        "session_id", "sessionId", "response_id", "responseId", "previous_response_id", "idempotency_key",
        "tool_name", "type", "headers", "store", "background", "conversation"
    };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "v1/models", NativeHttp.Bearer(key), ct);
        if (Property(raw, "backends") is not { ValueKind: JsonValueKind.Object } backends)
            throw new JsonException("Missing HarnessRouter backends catalog.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var backend in backends.EnumerateObject())
        {
            var harness = backend.Name.Equals("claude", StringComparison.OrdinalIgnoreCase) ? "claude-code" : backend.Name;
            if (!ValidHarness(harness) || backend.Value.ValueKind != JsonValueKind.Object) continue;
            var title = harness == "claude-code" ? "Claude Code" : harness;
            var defaultModel = String(backend.Value, "default");
            if (seen.Add(harness)) yield return CatalogModel(harness, $"{title} (default)", defaultModel is null ? null : $"Default backend model: {defaultModel}");
            foreach (var row in Array(Property(backend.Value, "models")))
            {
                var model = row.ValueKind == JsonValueKind.String ? row.GetString() : String(row, "id") ?? String(row, "model");
                if (!ValidReference(model) || !seen.Add($"{harness}/{model}")) continue;
                yield return CatalogModel($"{harness}/{model}", $"{title} {String(row, "name") ?? model}", String(row, "description"));
            }
        }
    }

    private static Model CatalogModel(string model, string name, string? description) => new()
        { Id = model, Name = name, Description = description, OwnedBy = "HarnessRouter", Type = "language", Tags = ["agent"] };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var turn = BuildTurn(request, headers, false);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outgoing = SendTurn(turn, key, headers, false);
        using var upstream = await NativeHttp.SendAsync(client, outgoing, ct);
        var response = Safe(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        var state = new TurnOutput(turn);
        foreach (var _ in state.Finish(response, String(response, "status") ?? "completed")) { }
        return state.Result!;
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = BuildTurn(request, headers, true);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outgoing = SendTurn(turn, key, headers, true);
        using var upstream = await NativeHttp.SendAsync(client, outgoing, ct);
        var state = new TurnOutput(turn);
        var chars = 0L;
        await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(upstream, ct))
        {
            if (data == "[DONE]") break;
            if ((chars += data.Length) > 8 * 1024 * 1024 || state.Events.Count >= 8192)
                throw new IOException("HarnessRouter exceeded the turn event limit.");
            using var document = JsonDocument.Parse(data);
            var frame = Safe(document.RootElement, key);
            var response = Property(frame, "response") is { ValueKind: JsonValueKind.Object } nested ? nested : frame;
            var type = String(frame, "type") ?? eventName;
            if (type is "response.completed" or "response.incomplete" or "response.failed" or "response.error" or "error")
            {
                foreach (var part in state.Finish(response, type is "error" or "response.error" ? "failed" : type[9..])) yield return part;
                yield break;
            }

            state.Events.Add(frame);
            if (type is "response.created" or "response.in_progress") state.ReadIdentity(response);
            foreach (var part in state.Start()) yield return part;
            if (type == "response.output_text.delta" && (String(frame, "delta") ?? String(frame, "text")) is { Length: > 0 } delta)
                foreach (var part in state.Delta(Indexes(frame), delta)) yield return part;
            if ((type is "response.output_item.added" or "response.output_item.done") && Property(frame, "item") is { ValueKind: JsonValueKind.Object } item)
                foreach (var part in state.ObserveItem(Index(frame, "output_index"), item, type == "response.output_item.done")) yield return part;
        }
        foreach (var part in state.Finish(default, "failed", "HarnessRouter ended without a terminal response.")) yield return part;
    }

    private static Turn BuildTurn(ResponseRequest request, IReadOnlyDictionary<string, string> headers, bool stream)
    {
        var model = request.Model ?? "";
        var route = model.Split('/', 2);
        var harness = route[0];
        var backend = route.Length == 2 ? route[1] : null;
        if (!ValidHarness(harness) || backend is not null && !ValidReference(backend))
            throw new ProviderRequestException("HarnessRouter requires a harness or harness/backend model ID.");
        var input = AgentResponses.LatestText(request) ?? request.Instructions;
        if (string.IsNullOrWhiteSpace(input)) throw new ProviderRequestException("HarnessRouter requires a user task.");

        var scoped = request.AdditionalProperties?.Where(field => field.Key is Id or "providerOptions" or "providerMetadata")
            .ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal);
        var native = NativeMediaOptions.Read(Id, scoped, new HashSet<string>(StringComparer.OrdinalIgnoreCase), legacyMetadata: true);
        var receipt = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "session_id");
        foreach (var selectedHarness in new[] { String(receipt, "harness_id"), ReadText(native, "harness_id") })
            if (selectedHarness is not null && selectedHarness != harness) throw new ProviderRequestException("HarnessRouter session belongs to another harness.");
        if (String(receipt, "model_id") is { } receiptModel && receiptModel != model
            || Property(receipt, "backend_model").ValueKind != JsonValueKind.Undefined && String(receipt, "backend_model") != backend
            || ReadText(native, "backend_model") is { } selectedBackend && selectedBackend != backend)
            throw new ProviderRequestException("HarnessRouter session belongs to another backend model.");

        var metadata = request.Metadata?.ToDictionary(field => field.Key, field => JsonSerializer.SerializeToElement(field.Value, Json), StringComparer.Ordinal) ?? new();
        if (native.TryGetValue("metadata", out var configured) && configured.ValueKind != JsonValueKind.Null)
        {
            if (configured.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("HarnessRouter metadata must be an object.");
            foreach (var field in configured.EnumerateObject()) metadata[field.Name] = field.Value;
        }
        var session = SameReference("session ID", String(receipt, "session_id"), ReadText(native, "session_id"), ReadText(native, "sessionId"),
            ReadText(metadata, "session_id"), ReadText(metadata, "sessionId"));
        var previous = SameReference("previous response ID", String(receipt, "response_id"), request.PreviousResponseId,
            ReadText(native, "response_id"), ReadText(native, "responseId"), ReadText(native, "previous_response_id"));
        if ((session is null) != (previous is null)) throw new ProviderRequestException("HarnessRouter continuation requires both session_id and previous_response_id.");
        foreach (var name in metadata.Keys.Where(name => name.Equals("session_id", StringComparison.OrdinalIgnoreCase) || name.Equals("sessionId", StringComparison.OrdinalIgnoreCase)).ToArray())
            metadata.Remove(name);
        if (session is not null) NativeMediaOptions.Set(metadata, "session_id", session);

        var body = NativeMediaOptions.ReadFlat(Id, native, Controls);
        if (metadata.Count > 0) NativeMediaOptions.Set(body, "metadata", metadata);
        if (previous is not null) NativeMediaOptions.Set(body, "previous_response_id", previous);
        if (backend is not null) NativeMediaOptions.Set(body, "model", backend);
        NativeMediaOptions.Set(body, "input", input);
        NativeMediaOptions.Set(body, "stream", stream);
        var idempotency = headers.FirstOrDefault(field => field.Key.Equals(Idempotency, StringComparison.OrdinalIgnoreCase)).Value;
        var optionKey = ReadText(native, "idempotency_key");
        if (idempotency is not null && optionKey is not null && idempotency != optionKey)
            throw new ProviderRequestException("Conflicting HarnessRouter idempotency keys.");
        idempotency ??= optionKey ?? Guid.NewGuid().ToString("D");
        if (idempotency.Length is 0 or > 255 || idempotency.Any(c => c is < '!' or > '~'))
            throw new ProviderRequestException("Invalid HarnessRouter idempotency key.");
        return new(model, harness, backend, session, idempotency, body);
    }

    private static HttpRequestMessage SendTurn(Turn turn, string key, IReadOnlyDictionary<string, string> headers, bool stream)
        => NativeHttp.Post($"{turn.Harness}/v1/responses", turn.Payload, outbound =>
        {
            outbound.Authorization = new("Bearer", key);
            outbound.TryAddWithoutValidation(Idempotency, turn.IdempotencyKey);
        }, headers, Json, stream ? "text/event-stream" : "application/json");

    private static bool ValidHarness(string value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool ValidReference(string? value) => value is { Length: > 0 and <= 512 } && !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl);
    private static string? ReadText(IReadOnlyDictionary<string, JsonElement> values, string name) => values.GetValueOrDefault(name) switch
    {
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        _ => throw new ProviderRequestException($"HarnessRouter {name} must be a string.")
    };
    private static string? SameReference(string label, params string?[] values)
    {
        var supplied = values.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (supplied.Length > 1 || supplied.Any(value => !ValidReference(value))) throw new ProviderRequestException($"Invalid or conflicting HarnessRouter {label}.");
        return supplied.SingleOrDefault();
    }
    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);
    private static int Index(JsonElement frame, string name) => Property(frame, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var index) ? index : 0;
    private static (int, int) Indexes(JsonElement frame) => (Index(frame, "output_index"), Index(frame, "content_index"));

    private sealed record Turn(string Model, string Harness, string? Backend, string? Session, string IdempotencyKey, Dictionary<string, JsonElement> Payload);

    private sealed class TurnOutput(Turn turn)
    {
        private readonly Dictionary<(int, int), (int Index, string Id, StringBuilder Text)> text = [];
        private readonly Dictionary<string, (int Index, ResponseMcpCallItem Item)> pending = new(StringComparer.Ordinal);
        private readonly HashSet<string> emitted = new(StringComparer.Ordinal);
        private AgentResponses? wire;
        private string? responseId;
        private string? sessionId = turn.Session;
        private long? created;
        public List<JsonElement> Events { get; } = [];
        public ResponseResult? Result { get; private set; }

        internal void ReadIdentity(JsonElement response)
        {
            var candidate = String(response, "id");
            var metadata = Property(response, "metadata");
            var session = String(metadata, "session_id") ?? String(metadata, "sessionId");
            if (candidate is not null && (!ValidReference(candidate) || responseId is not null && responseId != candidate)
                || session is not null && (!ValidReference(session) || sessionId is not null && sessionId != session))
                throw new JsonException("HarnessRouter returned inconsistent response or session IDs.");
            responseId ??= candidate;
            sessionId ??= session;
            var time = Property(response, "created_at");
            if (time.ValueKind == JsonValueKind.Number && time.TryGetInt64(out var value)) created ??= value;
        }

        internal IEnumerable<ResponseStreamPart> Start()
        {
            if (wire is not null) yield break;
            wire = new(turn.Model, Id, responseId, created);
            yield return wire.Created();
        }

        internal IEnumerable<ResponseStreamPart> Delta((int, int) key, string delta)
        {
            if (!text.TryGetValue(key, out var item))
            {
                item = (wire!.NextIndex, $"msg_harnessrouter_{Guid.NewGuid():N}", new StringBuilder());
                text[key] = item;
                foreach (var part in wire.StartText(item.Id)) yield return part;
            }
            item.Text.Append(delta);
            yield return wire!.TextDelta(item.Index, delta, item.Id);
        }

        internal IEnumerable<ResponseStreamPart> ObserveItem(int index, JsonElement item, bool completed)
        {
            if (String(item, "type") is "message" or "output_text") yield break;
            var identity = String(item, "id") is { } id ? "id:" + id : $"index:{index}";
            if (emitted.Contains(identity)) yield break;
            var arguments = Property(item, "arguments");
            if (arguments.ValueKind == JsonValueKind.String)
                try { arguments = AgentWireMetadata.Safe(JsonSerializer.Deserialize<JsonElement>(arguments.GetString()!)); } catch (JsonException) { }
            var activity = AgentWireMetadata.Activity(Id, pending.GetValueOrDefault(identity).Item?.Id ?? $"harnessrouter-activity-{Guid.NewGuid():N}",
                String(item, "name") ?? String(item, "type") ?? "harness_activity", item,
                arguments.ValueKind == JsonValueKind.Undefined ? item : arguments, failed: String(item, "status") is "failed" or "error");
            if (!completed)
            {
                if (!pending.TryAdd(identity, (wire!.NextIndex, activity))) yield break;
                yield return wire.StartTool(new() { Id = activity.Id, Name = activity.Name, ServerLabel = Id,
                    Arguments = activity.Arguments, Status = "in_progress" });
            }
            else
            {
                emitted.Add(identity);
                if (pending.Remove(identity, out var started)) yield return wire!.EndTool(started.Index, activity);
                else foreach (var part in wire!.Tool(activity)) yield return part;
            }
        }

        internal IEnumerable<ResponseStreamPart> Finish(JsonElement response, string status, string? error = null)
        {
            if (response.ValueKind != JsonValueKind.Undefined && error is null)
            {
                if (response.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a HarnessRouter response object.");
                if (status != "failed") ReadIdentity(response);
            }
            foreach (var part in Start()) yield return part;
            if (status is not ("completed" or "incomplete" or "failed")) throw new JsonException("Unexpected HarnessRouter terminal status.");
            if (status != "failed" && (responseId is null || sessionId is null))
                throw new JsonException("HarnessRouter did not return a response ID and metadata.session_id.");

            var outputIndex = 0;
            foreach (var item in Array(Property(response, "output")))
            {
                if (String(item, "type") is "message" or "output_text")
                {
                    var content = String(item, "type") == "output_text" ? [item] : Array(Property(item, "content")).ToArray();
                    for (var index = 0; index < content.Length; index++)
                    {
                        if ((String(content[index], "text") ?? String(content[index], "output_text")) is not { Length: > 0 } value) continue;
                        var key = (outputIndex, index);
                        var written = text.TryGetValue(key, out var current) ? current.Text.ToString() : "";
                        if (value.Length > written.Length && value.StartsWith(written, StringComparison.Ordinal))
                            foreach (var part in Delta(key, value[written.Length..])) yield return part;
                    }
                }
                else foreach (var part in ObserveItem(outputIndex, item, true)) yield return part;
                outputIndex++;
            }
            if (text.Count == 0 && String(response, "output_text") is { Length: > 0 } fallback)
                foreach (var part in Delta((0, 0), fallback)) yield return part;
            foreach (var (index, item) in pending.Values)
                yield return wire!.EndTool(index, item);
            foreach (var item in text.Values)
                foreach (var part in wire!.EndText(item.Index, item.Text.ToString(), itemId: item.Id)) yield return part;

            if (status != "failed")
            {
                // Every turn can advance previous_response_id even though the session ID is unchanged.
                var receipt = JsonSerializer.SerializeToElement(new { session_id = sessionId, response_id = responseId,
                    harness_id = turn.Harness, backend_model = turn.Backend, model_id = turn.Model }, Json);
                foreach (var part in wire!.Tool(AgentWireMetadata.Activity(Id, ReceiptPrefix + Guid.NewGuid().ToString("N"), SessionTool, receipt))) yield return part;
            }
            var usage = Property(response, "usage") is { ValueKind: JsonValueKind.Object } tokens ? tokens.Deserialize<ResponseUsage>(ResponseJson.Default) : null;
            Result = wire!.Result(status, new { harness_id = turn.Harness, backend_model = turn.Backend, response_id = responseId,
                session_id = sessionId, raw = response.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : response, events = Events }, usage);
            if (status == "failed")
            {
                Result.Error = new() { Code = "harnessrouter_turn_failed", Message = error ?? String(Property(response, "error"), "message")
                    ?? String(response, "message") ?? "HarnessRouter turn failed." };
                yield return wire.Failed(Result);
            }
            else if (status == "incomplete")
            {
                if (Property(response, "incomplete_details") is { ValueKind: JsonValueKind.Object } details) Result.IncompleteDetails = details;
                yield return wire.Incomplete(Result);
            }
            else yield return wire.Finished(Result);
        }
    }
}
