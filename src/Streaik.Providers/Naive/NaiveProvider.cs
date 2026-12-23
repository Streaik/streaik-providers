using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NaiveRegistration
{
    public static IServiceCollection AddNaive(this IServiceCollection services) => NaiveProvider.Register(services);
}

internal sealed partial class NaiveProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "Naive", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "naive", SessionTool = "naive_session", ReceiptPrefix = "naive-session-", ApprovalPrefix = "naive-approval-";
    private const string Sessions = "v1/sessions";
    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();
    private static readonly HashSet<string> SessionFields = new(StringComparer.Ordinal)
        { "agent_version", "window", "budget_micro_usd", "deployment_id", "identity", "output_schema", "structured_output_required", "mode", "outcome", "metadata" };
    private static readonly HashSet<string> MessageFields = new(StringComparer.Ordinal) { "interrupt", "queue", "model", "mode" };

    internal static IServiceCollection Register(IServiceCollection services) => Register<NaiveProvider>(services, Id, "https://api.vetta.sh/");
    protected override bool IsSessionModel(string model) => model.StartsWith("agt_", StringComparison.Ordinal) && model.Length > 4 && Identifier(model);
    protected override bool IsValidReference(SessionAgentReference reference) => SessionId(reference.Session)
        && long.TryParse(reference.Cursor, NumberStyles.None, CultureInfo.InvariantCulture, out _)
        && long.TryParse(reference.Run, NumberStyles.None, CultureInfo.InvariantCulture, out var version) && version > 0;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = Client();
        string? after = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var agents = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var path = "v1/agents?limit=100" + (after is null ? "" : "&after=" + Uri.EscapeDataString(after));
            var page = await GetAsync(client, path, key, ct);
            if (Property(page, "data") is not { ValueKind: JsonValueKind.Array } rows) throw new JsonException("Naive did not return an agent list.");
            foreach (var row in rows.EnumerateArray())
                if (String(row, "id") is { } id && IsSessionModel(id) && !id.Contains(key, StringComparison.Ordinal) && agents.Add(id))
                    yield return new() { Id = id, Name = Redact(String(row, "name") ?? id, key), Description = String(row, "description") is { } description
                        ? Redact(description, key) : null, OwnedBy = "Naive", Type = "language", Tags = ["agent"] };
            if (Property(page, "has_more").ValueKind == JsonValueKind.False) yield break;
            after = String(page, "next_cursor");
            if (Property(page, "has_more").ValueKind != JsonValueKind.True || after is not { Length: > 0 and <= 4096 } || !cursors.Add(after))
                throw new JsonException("Naive did not return an advancing agent cursor.");
        } while (true);
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = Key();
        var (previous, text, replies) = ReadInput(request);
        var model = request.Model!;
        var options = Options(request);
        if (options.Keys.Any(x => x is "session_id" or "session_reference" or "agent_id" or "after_seq"))
            throw new ProviderRequestException("Select the Naive agent by model and replay its protected receipt for session continuation.", 422);
        var questionReplies = (request.Input?.Items ?? []).Reverse().TakeWhile(item => item is not ResponseInputMessage { Role: ResponseRole.User }
                && !(item is ResponseMcpCallItem { Id: { } id } && id == previous?.Item))
            .OfType<ResponseFunctionCallOutputItem>().Where(item => item.CallId?.StartsWith(QuestionPrefix, StringComparison.Ordinal) == true).ToArray();
        var action = TakeString(options, "session_action") ?? (text is null ? "resume" : "message");
        var idempotency = TakeString(options, "idempotency_key") ?? headers.FirstOrDefault(x => x.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value;
        if (idempotency is not null && (idempotency.Length is 0 or > 255 || idempotency.Any(c => c is < '!' or > '~')))
            throw new ProviderRequestException("Invalid Naive idempotency key.", 422);
        var decisions = replies.Length + questionReplies.Length;
        if (action is not ("message" or "resume" or "interrupt" or "cancel")
            || decisions > 1 || decisions > 0 && (text is not null || action != "resume" || previous is null)
            || action == "resume" && text is not null || action == "cancel" && text is not null
            || action == "message" && text is null || previous is null && action != "message")
            throw new ProviderRequestException("Provide a new Naive message or a protected session receipt with one continuation action.", 422);

        using var client = Client();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var cursor = previous is null ? 0 : long.Parse(previous.Cursor!, CultureInfo.InvariantCulture);
        long version;
        string session;
        var waitForRun = previous?.Active == true && Property(previous.State ?? default, "wait_for_run").ValueKind == JsonValueKind.True;
        JsonElement state;
        JsonElement stopped = default;
        if (previous is null)
        {
            var body = SelectFields(options, SessionFields);
            body["agent_id"] = Element(model);
            body["message"] = Element(text);
            state = await PostAsync(client, Sessions, body, key, idempotency ?? Guid.NewGuid().ToString("N"), token);
            session = String(state, "id") ?? throw new JsonException("Naive did not return a session ID.");
            version = ValidateSession(state, session, model);
        }
        else
        {
            session = previous.Session;
            var path = SessionPath(session);
            state = await GetAsync(client, path, key, token);
            version = ValidateSession(state, session, model);
            if (version.ToString(CultureInfo.InvariantCulture) != previous.Run || (Number(state, "last_seq") ?? -1) < cursor) throw Stale();
            var latest = Number(state, "last_seq")!.Value;
            var running = String(state, "status") is "running" or "queued";
            if (action != "resume" && Terminal(state)) throw new ProviderRequestException("The Naive session has already ended.", 409);
            if (decisions > 0)
            {
                if (running || Terminal(state)) throw Stale();
                var (route, body) = Decide(state, previous, replies.SingleOrDefault(), questionReplies.SingleOrDefault(), options, key);
                state = await PostAsync(client, path + route, body, key, null, token);
                ValidateSession(state, session, model);
                cursor = latest;
                waitForRun = false;
                if (!Busy(state) && (Number(state, "last_seq") == cursor || String(state, "stop_reason") is "awaiting_answer" or "awaiting_approval"))
                {
                    cursor = Number(state, "last_seq")!.Value;
                    stopped = state;
                }
            }
            else if (action == "message")
            {
                var body = SelectFields(options, MessageFields);
                var interrupt = Flag(body, "interrupt");
                var queue = Flag(body, "queue");
                if (interrupt && queue) throw new ProviderRequestException("Naive queue and interrupt cannot be combined.", 422);
                if (running && !interrupt && !queue || latest != cursor && !(running && (interrupt || queue))) throw Stale();
                body["message"] = Element(text);
                var accepted = await PostAsync(client, path + "/messages", body, key, idempotency ?? Guid.NewGuid().ToString("N"), token);
                if (String(accepted, "session_id") != session || Number(accepted, "accepted_seq") is not { } seq || seq < cursor)
                    throw new JsonException("Naive did not return a valid accepted message cursor.");
                cursor = seq;
                // A previously running turn can still log events after the acceptance of a queued or steering message.
                waitForRun = running;
            }
            else if (action is "interrupt" or "cancel")
            {
                if (!previous.Active && latest != cursor) throw Stale();
                state = await PostAsync(client, path + "/" + action, text is null ? new { } : (object)new { message = text }, key, null, token);
                ValidateSession(state, session, model);
                cursor = latest;
                waitForRun = text is not null && running;
                if (Terminal(state) || text is null && !Busy(state))
                {
                    cursor = Number(state, "last_seq") ?? cursor;
                    stopped = state;
                }
            }
            else if (!Busy(state) && latest == cursor) stopped = state;
        }

        var wire = new AgentResponses(model, Id);
        var output = new TurnOutput(wire, key);
        var rawState = Safe(state, key);
        var usage = Usage(Property(state, "token_usage"), state, key);
        yield return wire.Created();
        if (stopped.ValueKind == JsonValueKind.Undefined)
        {
            var opened = Checkpoint(true, previous?.Approvals, waitForRun);
            foreach (var part in wire.Tool(opened)) yield return part;
            yield return wire.InProgress(new { session_id = session, after_seq = cursor, raw = rawState });
        }

        JsonElement idleEnvelope = default;
        var streamPath = SessionPath(session) + "/stream?after_seq=";
        for (var attempt = 0; stopped.ValueKind == JsonValueKind.Undefined && attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), token);
            using var outbound = SseGet(streamPath + Cursor(cursor), key);
            using var upstream = await OpenStreamAsync(client, outbound, token);
            if (upstream is null) continue;
            await using var events = NativeHttp.ReadSseFramesAsync(upstream, token, dispatchTrailingFrame: false).GetAsyncEnumerator();
            while (await ReadNextAsync(events, token))
            {
                var (name, eventId, payload) = events.Current;
                if (payload == "[DONE]") break;
                var frame = JsonSerializer.Deserialize<JsonElement>(payload);
                if (Number(frame, "seq") is not { } seq || String(frame, "session_id") != session
                    || eventId is not null && eventId != Cursor(seq) || String(frame, "type") is not { } type
                    || name is not (null or "message") && name != type) throw new JsonException("Invalid Naive session event.");
                if (seq <= cursor) continue;
                if (seq != cursor + 1) break; // Reopen from the last fully processed event instead of skipping a gap.
                var data = Property(frame, "data");
                cursor = seq;
                // Delta text is already projected with cross-frame credential redaction. Do not expose a second, raw copy.
                if (type != "message.delta")
                    yield return wire.InProgress(new { session_id = session, after_seq = cursor, @event = type, raw = Safe(frame, key) }, includeOutput: false);
                if (waitForRun && type != "session.running") continue;
                if (type == "session.running") waitForRun = false;
                if (type == "session.usage") usage = Usage(Property(data, "token_usage"), data, key) ?? usage;
                foreach (var part in output.Project(type, data)) yield return part;
                if (type != "session.idle") continue;
                // Background jobs and grading can wake an idle session. Only a genuinely parked or finished turn closes this stream.
                if (StillWorking(data)) continue;
                stopped = data;
                idleEnvelope = frame;
                break;
            }
        }

        foreach (var part in output.Close()) yield return part;
        if (stopped.ValueKind == JsonValueKind.Undefined)
        {
            // A missing event is not evidence that the upstream run ended; leave a replayable active receipt.
            foreach (var part in wire.Tool(Checkpoint(true, previous?.Approvals, waitForRun))) yield return part;
            yield return wire.Incomplete(wire.Result("incomplete", new { session_id = session, after_seq = cursor, stop_reason = "stream_disconnected" }, usage));
            yield break;
        }

        // The idle frame has the stop reason but not the session status (in particular, interrupted vs cancelled).
        if (idleEnvelope.ValueKind == JsonValueKind.Object)
        {
            state = await GetAsync(client, SessionPath(session), key, token);
            ValidateSession(state, session, model);
        }
        var reason = String(stopped, "stop_reason");
        var status = String(state, "status");
        var sameSnapshot = Number(state, "last_seq") == cursor;
        var pendingSource = Property(stopped, "pending_actions").ValueKind == JsonValueKind.Array ? stopped : sameSnapshot ? state : default;
        var pending = BuildPending(pendingSource, session, key).ToArray();
        foreach (var item in pending)
            foreach (var part in item.Project(wire)) yield return part;
        // Decisions are generated from the same signed checkpoint as the parked tool or question.
        var approvals = pending.Length == 0 ? null : pending.ToDictionary(x => x.Id, x => x.NativeId, StringComparer.Ordinal);
        foreach (var part in wire.Tool(Checkpoint(false, approvals, false))) yield return part;
        var metadata = new { session_id = session, agent_version = version, after_seq = cursor, status, stop_reason = reason,
            structured_output = Safe(Property(stopped, "structured_output"), key), pending_actions = Safe(Property(pendingSource, "pending_actions"), key),
            raw = Safe(idleEnvelope.ValueKind == JsonValueKind.Object ? idleEnvelope : stopped, key), session = Safe(state, key) };
        if (reason == "error" || sameSnapshot && status == "failed")
            yield return wire.Failed(metadata, "Naive reported a failed turn.", usage);
        else if (sameSnapshot && status == "cancelled" || reason is not ("end_turn" or "awaiting_input" or "awaiting_answer" or "awaiting_approval")
            && !(sameSnapshot && status == "completed"))
            yield return wire.Incomplete(wire.Result("incomplete", metadata, usage));
        else yield return wire.Finished(metadata, usage);

        ResponseMcpCallItem Checkpoint(bool active, Dictionary<string, string>? approvals, bool awaitingRun) =>
            Receipt(session, Cursor(cursor), active, approvals, run: Cursor(version), model: model,
                state: awaitingRun ? Element(new { wait_for_run = true }) : null).Item;
    }

    private static Dictionary<string, JsonElement> SelectFields(Dictionary<string, JsonElement> options, HashSet<string> supported)
        => options.Where(x => supported.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
    private static bool Flag(Dictionary<string, JsonElement> options, string name) => options.GetValueOrDefault(name).ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False or JsonValueKind.Undefined => false,
        _ => throw new ProviderRequestException($"Naive {name} must be a boolean.", 422)
    };
    private static string? TakeString(Dictionary<string, JsonElement> options, string name)
        => !options.Remove(name, out var value) ? null : value.ValueKind == JsonValueKind.String ? value.GetString()
            : throw new ProviderRequestException($"Naive {name} must be a string.", 422);

    private static bool SessionId(string? id) => id is { Length: > 4 } && id.StartsWith("ses_", StringComparison.Ordinal) && Identifier(id);
    private static string SessionPath(string session) => Sessions + "/" + Uri.EscapeDataString(session);
    private static string Cursor(long cursor) => cursor.ToString(CultureInfo.InvariantCulture);
    private static bool Terminal(JsonElement state) => String(state, "status") is "completed" or "failed" or "cancelled";
    private static bool StillWorking(JsonElement data) => String(data, "stop_reason") == "awaiting_delegation"
        || Array(Property(data, "background")).Any() && String(data, "stop_reason") is "end_turn" or "awaiting_input";
    private static bool Busy(JsonElement state) => String(state, "status") is "queued" or "running" || !Terminal(state) && StillWorking(state);
    private static ProviderRequestException Stale() => new("The Naive session checkpoint is stale or the requested action is no longer pending. Resume before sending another turn.", 409);

    private static long ValidateSession(JsonElement state, string session, string model) => SessionId(session) && String(state, "id") == session
        && String(state, "agent_id") == model && Number(state, "agent_version") is > 0 and { } version && Number(state, "last_seq") is not null
        ? version : throw new JsonException("Naive returned an invalid session or agent version.");

    private static Task<JsonElement> GetAsync(HttpClient client, string path, string key, CancellationToken ct)
        => NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct);

    private static async Task<JsonElement> PostAsync(HttpClient client, string path, object payload, string key, string? idempotency, CancellationToken ct)
    {
        using var request = NativeHttp.Post(path, payload, NativeHttp.Bearer(key), EmptyHeaders, Json, "application/json");
        if (idempotency is not null) request.Headers.Add("Idempotency-Key", idempotency);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static async Task<HttpResponseMessage?> OpenStreamAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try { return await NativeHttp.SendAsync(client, request, ct); }
        catch (HttpRequestException error) when (!ct.IsCancellationRequested && error.StatusCode is null) { return null; }
    }
}
