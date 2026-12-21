using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LatentStackRegistration
{
    public static IServiceCollection AddLatentStack(this IServiceCollection services) => LatentStackProvider.Register(services);
}

internal sealed class LatentStackProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "LatentStack", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "latentstack", SessionTool = "latentstack_session", ReceiptPrefix = "latentstack-session-";
    internal const string ApprovalPrefix = "latentstack-approval-";
    internal const string ApprovalNotice = "LatentStack is waiting for tool approval. Continue using /v1/responses or /api/chat.";
    private const string Sessions = "v1/agents/sessions";

    internal static IServiceCollection Register(IServiceCollection services) => Register<LatentStackProvider>(services, Id, "https://latentstack.dev/");

    protected override bool IsSessionModel(string model) => model is { Length: > 0 and <= 512 }
        && model.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c));

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = Client();
        var page = await NativeHttp.GetAsync<ModelResponse>(client, "v1/models", NativeHttp.Bearer(key), ct, ProviderModelJson.Options);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in page.Data)
        {
            if (model.Id is not { } id || !IsSessionModel(id) || model.ShutdownDate is not null
                || model.Type is not (null or "model" or "language") || !seen.Add(id)) continue;
            model.Type = "language";
            model.Tags = ["agent"];
            yield return model;
        }
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = Key();
        var (previous, text, replies) = ReadInput(request);
        var model = request.Model!;
        var options = Options(request);
        foreach (var field in new[] { "session_id", "session_reference", "session_input" })
            if (options.ContainsKey(field)) throw new ProviderRequestException("Replay the protected LatentStack session receipt to continue.", 422);
        if (text is null && previous?.Active != true || replies.Length > 0 && (text is not null || previous?.Approvals is not { Count: > 0 })) throw Stale();

        using var client = Client();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        var wire = new AgentResponses(model, Id);
        JsonElement snapshot = default;
        var seq = long.TryParse(previous?.Cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var saved) ? saved : 0;
        string session;
        var ownsRun = false;
        if (previous is null)
        {
            var configured = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (options.TryGetValue("agent", out var agent))
            {
                if (agent.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("LatentStack agent must be an object.", 422);
                foreach (var property in agent.EnumerateObject()) configured[property.Name] = property.Value;
            }
            configured["model"] = Element(model);
            if (request.Instructions is { } instructions) configured.TryAdd("instructions", Element(instructions));
            options["agent"] = Element(configured);
            options["input"] = Element(text);
            options.Remove("idempotencyKey", out var idempotency);
            using var create = NativeHttp.Post(Sessions, options, NativeHttp.Bearer(key), EmptyHeaders, Json, "application/json");
            if (idempotency.ValueKind != JsonValueKind.Undefined)
            {
                if (idempotency.ValueKind != JsonValueKind.String || idempotency.GetString() is not { Length: > 0 and <= 200 } value
                    || value.Any(c => c is < '!' or > '~')) throw new ProviderRequestException("Invalid LatentStack idempotencyKey.", 422);
                create.Headers.Add("Idempotency-Key", value);
            }
            using var response = await NativeHttp.SendAsync(client, create, token);
            snapshot = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
            session = String(snapshot, "id") is { } id && Identifier(id) ? id : throw new JsonException("LatentStack did not return a session ID.");
            // Replaying an idempotent create does not grant ownership of an already-existing run.
            ownsRun = idempotency.ValueKind == JsonValueKind.Undefined;
        }
        else
        {
            session = previous.Session;
            if (text is not null)
            {
                snapshot = await NativeHttp.GetAsync<JsonElement>(client, Path(session), NativeHttp.Bearer(key), token, Json);
                if (String(snapshot, "id") != session || String(snapshot, "status") is not ("idle" or "paused")
                    || Number(snapshot, "last_seq") is not { } latest || latest < seq || previous.Active && latest == seq) throw Stale();
                seq = latest;
                var input = new Dictionary<string, JsonElement> { ["type"] = Element("message"), ["text"] = Element(text) };
                if (options.TryGetValue("delivery", out var delivery)) input["delivery"] = delivery;
                if (options.TryGetValue("files", out var files) && files.ValueKind == JsonValueKind.Array) input["files"] = files;
                await SendInputAsync(client, key, session, input, token);
                ownsRun = true;
            }
            else if (replies.Length > 0)
            {
                var active = await PendingAsync(client, key, session, seq, token);
                var submitted = new HashSet<string>(StringComparer.Ordinal);
                var decisions = new List<(string RequestId, bool Approve)>();
                foreach (var reply in replies)
                {
                    if (reply.ApprovalRequestId is not { } id || !previous.Approvals!.TryGetValue(id, out var native)
                        || !active.ContainsKey(native) || !submitted.Add(native) || reply.Approve is not { } allow) throw Stale();
                    decisions.Add((native, allow));
                }
                foreach (var (requestId, approve) in decisions)
                    await SendInputAsync(client, key, session, new { type = "approval", request_id = requestId, reply = approve ? "once" : "reject" }, token);
                ownsRun = true;
            }
        }

        var settled = false;
        var tools = new Dictionary<string, (int Index, string Item, string Name, JsonElement Input)>(StringComparer.Ordinal);
        var usage = new TurnUsage();
        try
        {
            yield return wire.Created();
            var opened = Receipt(session, Cursor(seq), true, previous?.Approvals, model: model);
            foreach (var part in wire.Tool(opened.Item)) yield return part;
            yield return wire.InProgress(new { session_reference = opened.Token, session_id = session, raw = Safe(snapshot, key) });
            snapshot = default;
            if (text is null && previous?.Approvals is { Count: > 0 } && replies.Length == 0)
            {
                var pending = await PendingAsync(client, key, session, seq, token);
                if (pending.Count > 0)
                {
                    settled = true;
                    foreach (var part in Pause(wire, model, session, seq, pending, key, usage.Result())) yield return part;
                    yield break;
                }
            }

            for (var failures = 0; failures < 5; failures++)
            {
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
                connection.CancelAfter(TimeSpan.FromSeconds(60));
                using var http = SseGet(EventPath(session, seq), key);
                using var response = await OpenStreamAsync(client, http, token, connection.Token);
                await using var stream = response is null ? null : NativeHttp.ReadSseFramesAsync(response, connection.Token, dispatchTrailingFrame: false).GetAsyncEnumerator();
                while (stream is not null && await ReadFrameAsync(stream, token, connection.Token))
                {
                    connection.CancelAfter(TimeSpan.FromSeconds(60));
                    if (stream.Current.Data == "[DONE]") break;
                    var frame = JsonSerializer.Deserialize<JsonElement>(stream.Current.Data);
                    var type = String(frame, "type") ?? stream.Current.Event;
                    if (Number(frame, "seq") is not { } current)
                    {
                        if (type == "approval.requested" && String(frame, "request_id") is { } id && Identifier(id))
                        {
                            var pending = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [id] = frame };
                            settled = true; // Closing the stream must not cancel a run waiting for a human.
                            foreach (var part in Pause(wire, model, session, seq, pending, key, usage.Result())) yield return part;
                            yield break;
                        }
                        yield return wire.InProgress(new { session_id = session, @event = type, raw = Safe(frame, key) }, includeOutput: false);
                        if (type == "session.status") snapshot = frame;
                        continue;
                    }
                    if (current <= seq) continue;
                    seq = current;
                    failures = -1; // Durable progress resets the reconnect budget; snapshots do not.
                    var data = Property(frame, "data");
                    yield return wire.InProgress(new { session_id = session, @event = type, seq, raw = Safe(frame, key) }, includeOutput: false);
                    if (type == "text.ended" && String(data, "text") is { Length: > 0 } answer)
                        foreach (var part in wire.Text(Redact(answer, key))) yield return part;
                    else if (type == "step.ended") usage.Add(Property(data, "tokens"));
                    else if (type is "tool.called" or "tool.success" or "tool.failed")
                        foreach (var part in ToolEvent(wire, type, data, frame, tools, key)) yield return part;
                    else if (type is "run.completed" or "run.failed")
                    {
                        settled = true;
                        foreach (var part in CloseTools(wire, tools)) yield return part;
                        var done = Receipt(session, Cursor(seq), false, model: model);
                        foreach (var part in wire.Tool(done.Item)) yield return part;
                        var metadata = new { session_id = session, session_reference = done.Token, seq, @event = type, raw = Safe(frame, key) };
                        if (type == "run.failed") yield return wire.Failed(metadata, "LatentStack reported a run failure.", usage.Result());
                        else if (String(data, "status") is "cancelled" or "canceled" || Property(data, "cancelled").ValueKind == JsonValueKind.True)
                            yield return wire.Incomplete(wire.Result("incomplete", metadata, usage.Result()));
                        else yield return wire.Finished(metadata, usage.Result());
                        yield break;
                    }
                }
                if (String(snapshot, "status") is "failed" or "stopped" or "paused") break;
                if (failures >= 0 && failures < 4) await Task.Delay(TimeSpan.FromSeconds(failures + 1), token);
            }

            settled = true;
            foreach (var part in CloseTools(wire, tools)) yield return part;
            var resumable = String(snapshot, "status") is not ("failed" or "stopped" or "paused");
            var tail = Receipt(session, Cursor(seq), resumable, model: model);
            foreach (var part in wire.Tool(tail.Item)) yield return part;
            yield return wire.Failed(new { session_reference = tail.Token, session_id = session, seq, raw = Safe(snapshot, key) },
                "LatentStack ended the event stream before the run completed.", usage.Result());
        }
        finally
        {
            if (ownsRun && !settled && deadline.IsCancellationRequested)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await CancelRunAsync(client, key, session, seq, cleanup.Token); }
                catch (Exception e) when (e is HttpRequestException or ProviderRequestException or OperationCanceledException or IOException or JsonException) { }
            }
        }
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();
    private static string Path(string session) => Sessions + "/" + Uri.EscapeDataString(session);
    private static string EventPath(string session, long seq) => Path(session) + "/events?after=" + Cursor(seq);
    private static string Cursor(long seq) => seq.ToString(CultureInfo.InvariantCulture);
    private static ProviderRequestException Stale() => new("The LatentStack turn or approval is stale or does not match the session.", 409);

    internal async Task<bool> CancelAsync(string token, string model, CancellationToken ct)
    {
        var key = Key();
        var reference = ReadReference(token, model);
        if (!reference.Active || !long.TryParse(reference.Cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var seq)) return false;
        using var client = Client();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        return await CancelRunAsync(client, key, reference.Session, seq, deadline.Token);
    }

    private static async Task<bool> CancelRunAsync(HttpClient client, string key, string session, long seq, CancellationToken ct)
    {
        var snapshot = await NativeHttp.GetAsync<JsonElement>(client, Path(session), NativeHttp.Bearer(key), ct, Json);
        if (String(snapshot, "id") != session || String(snapshot, "status") is not ("running" or "waiting" or "provisioning")
            || Number(snapshot, "last_seq") is not { } latest || latest < seq) return false;
        // A session-wide cancel cannot target a run ID. Refuse an older receipt if its run has already ended.
        if (latest > seq)
        {
            using var request = SseGet(EventPath(session, seq), key);
            using var response = await NativeHttp.SendAsync(client, request, ct);
            await foreach (var frame in NativeHttp.ReadSseFramesAsync(response, ct, dispatchTrailingFrame: false))
            {
                if (frame.Data == "[DONE]") break;
                var data = JsonSerializer.Deserialize<JsonElement>(frame.Data);
                if (Number(data, "seq") is not { } n || n <= seq) continue;
                if (n != seq + 1 || String(data, "type") is "run.completed" or "run.failed") return false;
                seq = n;
                if (seq >= latest) break;
            }
            if (seq < latest) return false;
        }
        await SendInputAsync(client, key, session, new { type = "cancel" }, ct);
        return true;
    }

    private static async Task SendInputAsync(HttpClient client, string key, string session, object input, CancellationToken ct)
    {
        var accepted = await NativeHttp.PostAsync<object, JsonElement>(client, Path(session) + "/events", input, NativeHttp.Bearer(key), EmptyHeaders, Json, ct);
        if (Property(accepted, "accepted").ValueKind != JsonValueKind.True) throw Stale();
    }

    private static async Task<bool> ReadFrameAsync<T>(IAsyncEnumerator<T> stream, CancellationToken outer, CancellationToken connection)
    {
        try { return await ReadNextAsync(stream, outer); }
        catch (OperationCanceledException) when (!outer.IsCancellationRequested && connection.IsCancellationRequested) { return false; }
    }

    private static async Task<HttpResponseMessage?> OpenStreamAsync(HttpClient client, HttpRequestMessage request, CancellationToken outer, CancellationToken connection)
    {
        try { return await NativeHttp.SendAsync(client, request, connection); }
        catch (OperationCanceledException) when (!outer.IsCancellationRequested && connection.IsCancellationRequested) { return null; }
        catch (HttpRequestException error) when (error.StatusCode is null && !outer.IsCancellationRequested) { return null; }
    }

    private static async Task<Dictionary<string, JsonElement>> PendingAsync(HttpClient client, string key, string session, long seq, CancellationToken ct)
    {
        using var request = SseGet(EventPath(session, seq), key);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await NativeHttp.SendAsync(client, request, deadline.Token);
        await foreach (var frame in NativeHttp.ReadSseFramesAsync(response, deadline.Token, dispatchTrailingFrame: false))
        {
            var data = JsonSerializer.Deserialize<JsonElement>(frame.Data);
            if (String(data, "type") != "session.status") continue;
            return Array(Property(data, "pending_approvals")).Where(row => Identifier(String(row, "request_id")))
                .GroupBy(row => String(row, "request_id")!, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        }
        throw Stale();
    }

    private IEnumerable<ResponseStreamPart> Pause(AgentResponses wire, string model, string session, long seq, Dictionary<string, JsonElement> pending, string key, ResponseUsage? usage)
    {
        var approvalIds = pending.Keys.ToDictionary(_ => ApprovalPrefix + Guid.NewGuid().ToString("N"), id => id, StringComparer.Ordinal);
        var paused = Receipt(session, Cursor(seq), true, approvalIds, model: model);
        foreach (var part in wire.Tool(paused.Item)) yield return part;
        foreach (var (id, native) in approvalIds)
        {
            var frame = pending[native];
            var args = Element(new { resources = Safe(Property(frame, "resources"), key), metadata = Safe(Property(frame, "metadata"), key) });
            foreach (var part in wire.Approval(new() { Id = id, ServerLabel = Id,
                Name = Redact(String(frame, "action") ?? "approval", key), Arguments = args.GetRawText() })) yield return part;
        }
        var result = wire.Result("incomplete", new { session_reference = paused.Token, session_id = session, seq, status = "tool_approval" }, usage);
        result.IncompleteDetails = Element(new { reason = "requires_action" });
        yield return wire.Incomplete(result);
    }

    private static IEnumerable<ResponseStreamPart> ToolEvent(AgentResponses wire, string type, JsonElement data, JsonElement frame,
        Dictionary<string, (int Index, string Item, string Name, JsonElement Input)> tools, string key)
    {
        var native = String(data, "tool_call_id") ?? String(data, "call_id") ?? String(data, "id");
        var name = Redact(String(data, "tool") ?? "tool", key);
        if (type == "tool.called")
        {
            var item = "latentstack-tool-" + Guid.NewGuid().ToString("N");
            var input = Safe(Property(data, "input"), key);
            if (native is null)
            {
                foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, item, name, Safe(frame, key), input))) yield return part;
            }
            else if (tools.TryAdd(native, (wire.NextIndex, item, name, input)))
                yield return wire.StartTool(new() { Id = item, Name = name, ServerLabel = Id, Arguments = input.GetRawText(), Status = "in_progress" });
        }
        else if (native is not null && tools.Remove(native, out var call))
            yield return wire.EndTool(call.Index, AgentWireMetadata.Activity(Id, call.Item, call.Name, Safe(frame, key), call.Input, type == "tool.failed"));
        else
            foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, "latentstack-tool-" + Guid.NewGuid().ToString("N"), name, Safe(frame, key), failed: type == "tool.failed"))) yield return part;
    }

    private static IEnumerable<ResponseStreamPart> CloseTools(AgentResponses wire,
        Dictionary<string, (int Index, string Item, string Name, JsonElement Input)> tools)
    {
        foreach (var call in tools.Values)
            yield return wire.EndTool(call.Index, new() { Id = call.Item, Name = call.Name, ServerLabel = Id,
                Arguments = call.Input.GetRawText(), Status = "incomplete" });
    }

    private sealed class TurnUsage
    {
        private readonly Dictionary<string, long> totals = new(StringComparer.Ordinal);
        internal void Add(JsonElement tokens)
        {
            if (tokens.ValueKind != JsonValueKind.Object) return;
            var cache = Property(tokens, "cache");
            Add("input", Number(tokens, "input")); Add("output", Number(tokens, "output")); Add("reasoning", Number(tokens, "reasoning"));
            Add("cache_read", Number(cache, "read") ?? Number(tokens, "cache_read"));
            Add("cache_write", Number(cache, "write") ?? Number(tokens, "cache_write"));
        }
        private void Add(string name, long? count)
        {
            if (count is { } value) totals[name] = Math.Min(int.MaxValue, totals.GetValueOrDefault(name) + Math.Min(value, int.MaxValue));
        }
        private int? Get(string name) => totals.TryGetValue(name, out var value) ? (int)Math.Min(int.MaxValue, value) : null;
        internal ResponseUsage? Result()
        {
            if (totals.Count == 0) return null;
            var input = SumTokens(Get("input"), Get("cache_read"), Get("cache_write"));
            var output = Get("output");
            return new() { InputTokens = input, OutputTokens = output, TotalTokens = SumTokens(input, output),
                InputTokensDetails = new() { CachedTokens = Get("cache_read"), CacheWriteTokens = Get("cache_write") },
                OutputTokensDetails = new() { ReasoningTokens = Get("reasoning") }, Raw = Element(totals) };
        }
    }
}
