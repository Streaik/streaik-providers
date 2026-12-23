using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MobilerunRegistration
{
    public static IServiceCollection AddMobilerun(this IServiceCollection services) => MobilerunProvider.Register(services);
}

internal sealed partial class MobilerunProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "Mobilerun", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "mobilerun", SessionTool = "mobilerun_session", ReceiptPrefix = "mobilerun-session-", ApprovalPrefix = "mobilerun-approval-";
    private const string Chat = "assistant/chat/";
    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();

    internal static IServiceCollection Register(IServiceCollection services) => Register<MobilerunProvider>(services, Id, "https://api.mobilerun.ai/v1/");
    protected override bool IsSessionModel(string model) => Uuid(model);
    protected override bool IsValidReference(SessionAgentReference reference) => Uuid(reference.Session) && (reference.Run is null || Uuid(reference.Run));

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredKey() is not { Length: > 0 } key) yield break;
        using var client = Client();
        var result = await NativeHttp.GetAsync<JsonElement>(client, "agents", NativeHttp.Bearer(key), ct);
        if (Property(result, "agents") is not { ValueKind: JsonValueKind.Array } agents)
            throw new JsonException("Mobilerun did not return an agent list.");
        foreach (var agent in agents.EnumerateArray())
            if (String(agent, "status") == "active" && String(agent, "id") is { } id && Uuid(id))
                yield return new() { Id = id, Name = Redact(String(Property(agent, "profile"), "displayName") ?? id, key),
                    OwnedBy = "Mobilerun", Type = "language", Tags = ["agent"] };
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (previous, text, replies) = ReadInput(request);
        var key = Key();
        var model = request.Model!;
        var options = Options(request);
        var action = Take(options, "session_action") ?? (text is null ? "resume" : "message");
        var durable = Take(options, "approval_response");
        var title = Take(options, "title");
        var description = Take(options, "description");
        var agent = Take(options, "agent");
        var upstreamModel = Take(options, "model");
        var mark = previous?.State is { } state ? state.Deserialize<TurnMark>(Json) ?? new() : new();
        // A Vercel continuation can replay prior decisions along with the latest card in the same turn.
        if (mark.Decided is { Length: > 0 } handled)
            replies = replies.Where(reply => reply.ApprovalRequestId is not { } id || !handled.Contains(id, StringComparer.Ordinal)).ToArray();
        if (options.Count != 0 || request.PreviousResponseId is not null || request.Background == true || request.Store == true)
            throw new ProviderRequestException("Mobilerun requires a protected session receipt for continuation; only documented chat options are supported.", 422);
        if (action is not ("message" or "resume" or "abort") || (action == "message") != (text is not null)
            || previous is null && action != "message" || replies.Length > 1 || replies.Length == 1 && action != "resume"
            || durable is not null && (durable != "always" || replies.SingleOrDefault()?.Approve != true)
            || previous is not null && (title is not null || description is not null) || action != "message" && (agent is not null || upstreamModel is not null))
            throw new ProviderRequestException("Send a new Mobilerun message or replay the receipt with one continuation action.", 422);
        if (previous is null && request.Input?.Items?.OfType<ResponseInputMessage>().Any(x => x.Role == ResponseRole.Assistant) == true)
            throw new ProviderRequestException("Mobilerun assistant history requires its protected session receipt.", 422);

        var idempotency = headers.FirstOrDefault(x => x.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value;
        if (idempotency is not null && (idempotency.Length is < 1 or > 255 || idempotency.Any(c => c is < '!' or > '~')))
            throw new ProviderRequestException("Invalid Mobilerun idempotency key.", 422);
        using var client = Client();
        string session;
        if (previous is null)
        {
            var create = new Dictionary<string, string> { ["title"] = title ?? "Streaik conversation" };
            if (description is not null) create["description"] = description;
            if (agent is not null) create["agent"] = agent;
            using var outbound = Post($"agents/{model}/chat/sessions", create, key, idempotency ?? Guid.NewGuid().ToString("N"));
            using var created = await NativeHttp.SendAsync(client, outbound, ct);
            var record = Property(await NativeHttp.ReadAsync<JsonElement>(created, Json, ct), "session");
            session = String(record, "id") ?? "";
            if (!Uuid(session) || !SameUuid(String(record, "agentId"), model)) throw new JsonException("Mobilerun returned an invalid agent session.");
            if (created.Headers.TryGetValues("Idempotent-Replayed", out var replay) && replay.Any(v => v.Equals("true", StringComparison.OrdinalIgnoreCase)))
                throw new ProviderRequestException("This Mobilerun session creation was already used. Reconnect using its receipt; the message was not resent.", 409);
        }
        else session = previous.Session;

        var history = previous is null ? default : await History(client, session, key, ct);
        var turn = TurnId(history);
        var active = Active(history);
        var wire = new AgentResponses(model, Id);
        var output = new TurnOutput(wire, key, action == "message" ? new() : mark);
        var baseline = action == "message" ? turn : mark.Baseline;
        var decided = action == "message" ? [] : mark.Decided ?? [];
        Dictionary<string, string>? decisions = previous?.Approvals;

        if (action == "message" && (active || previous is not null && !string.Equals(previous.Run, turn, StringComparison.OrdinalIgnoreCase))) throw Stale();
        if (action != "message" && previous!.Run is { } expected && !SameUuid(expected, turn) && !mark.AwaitingAdmission) throw Stale();
        if (mark.AwaitingAdmission && action != "message" && turn == baseline) turn = null;
        if (action == "abort" && (!active || turn is null)) throw Stale();

        if (replies.SingleOrDefault() is { } reply)
        {
            if (!active || turn is null || reply.Approve is not { } allow || reply.ApprovalRequestId is not { } approval
                || decisions is null || !decisions.TryGetValue(approval, out var permissionId)
                || !Pending(history).Any(card => Permission(card) == permissionId)) throw Stale();
            using var answer = Post(Chat + "permission", new { sessionId = session, permissionId,
                response = allow ? durable ?? "once" : "reject" }, key);
            using var accepted = await NativeHttp.SendAsync(client, answer, ct);
            decisions = null;
            decided = [.. decided, approval];
        }
        if (action == "abort")
        {
            using var abort = Post(Chat + "abort", new { sessionId = session, expectedTurnId = turn }, key);
            using var stopped = await NativeHttp.SendAsync(client, abort, ct);
        }

        yield return wire.Created();
        if (action == "message")
        {
            // Return the session before sending: recovering an ambiguous send never retries the POST.
            foreach (var part in wire.Tool(Receipt(session, null, true, run: baseline, model: model,
                state: Element(new TurnMark(Baseline: baseline, AwaitingAdmission: true))).Item)) yield return part;
        }

        JsonElement pending = default;
        var question = false;
        var aborting = action == "abort";
        var shouldStream = action == "message" || active && turn is not null && !aborting;
        if (shouldStream)
        {
            using var outbound = action == "message" ? MessageRequest() : SseGet($"{Chat}stream?sessionId={session}", key);
            using var upstream = await Open(client, outbound, ct);
            if (upstream is not null && upstream.StatusCode != System.Net.HttpStatusCode.NoContent)
            {
                if (action == "message" && (!upstream.Headers.TryGetValues("X-Chat-Session-Id", out var values)
                    || !SameUuid(values.SingleOrDefault(), session))) throw new JsonException("Mobilerun returned the wrong chat session.");
                if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException("Mobilerun did not return an event stream.");
                await using var events = NativeHttp.ReadSseFramesAsync(upstream, ct, dispatchTrailingFrame: false).GetAsyncEnumerator();
                while (await ReadNextAsync(events, ct))
                {
                    var (_, _, data) = events.Current;
                    if (data == "[DONE]") break;
                    var frame = JsonSerializer.Deserialize<JsonElement>(data);
                    var type = String(frame, "type");
                    var tool = String(frame, "toolName");
                    if (type == "tool-input-available" && tool is "hitl-approval" or "question")
                    {
                        if (tool == "question")
                        {
                            if (action == "resume")
                            {
                                var current = await History(client, session, key, ct);
                                if (!SameUuid(turn, TurnId(current))) throw Stale();
                                if (!Active(current) || !Pending(current).Any(card => String(card, "type") == "tool-question"
                                    && String(card, "toolCallId") == String(frame, "toolCallId"))) continue;
                            }
                            question = true;
                            pending = frame;
                            break;
                        }
                        var permission = Permission(frame);
                        if (permission is null) throw new JsonException("Mobilerun returned an invalid approval card.");
                        // The reattach stream starts at the beginning, even after a decision. A replayed input is not a new approval.
                        if (replies.Length != 0 && previous?.Approvals?.ContainsValue(permission) == true) continue;
                        if (action == "resume")
                        {
                            var current = await History(client, session, key, ct);
                            if (!SameUuid(turn, TurnId(current))) throw Stale();
                            if (!Active(current) || !Pending(current).Any(card => Permission(card) == permission)) continue;
                        }
                        pending = frame;
                        break;
                    }
                    foreach (var part in output.Project(frame)) yield return part;
                    if (type is "finish" or "error" or "abort") break;
                }
            }
            history = await History(client, session, key, ct);
            var observed = TurnId(history);
            if (turn is not null && action == "resume" && !SameUuid(turn, observed)) throw Stale();
            turn = SameUuid(baseline, observed) ? null : observed;
            active = Active(history);
        }
        else if (aborting) { history = await History(client, session, key, ct); active = Active(history); }

        if (!aborting && turn is not null)
        {
            if (active && pending.ValueKind != JsonValueKind.Object)
            {
                pending = Pending(history).FirstOrDefault();
                question = String(pending, "type") == "tool-question";
            }
            if (!active) foreach (var part in output.Recover(history)) yield return part;
        }

        foreach (var part in output.Close()) yield return part;
        var next = output.Checkpoint(baseline, turn is null && (action == "message" || mark.AwaitingAdmission)) with { Decided = decided };
        decisions = null;
        if (active && turn is not null && !aborting && !question && Permission(pending) is { } nativeId
            && Pending(history).Any(card => Permission(card) == nativeId))
        {
            var approvalId = ApprovalPrefix + Guid.NewGuid().ToString("N");
            decisions = new() { [approvalId] = nativeId };
            foreach (var part in wire.Approval(new() { Id = approvalId, ServerLabel = Id, Name = "hitl-approval",
                Arguments = Safe(Property(pending, "input"), key).GetRawText() })) yield return part;
        }
        foreach (var part in wire.Tool(Receipt(session, null, active || next.AwaitingAdmission, decisions,
            run: turn ?? baseline, model: model, state: Element(next)).Item)) yield return part;

        var snapshot = Property(Property(history, "turn"), "turnState");
        var outcome = String(snapshot, "outcome");
        var metadata = new { session_id = session, turn_id = turn, turn = Safe(snapshot, key),
            status = aborting ? (active ? "abort_requested" : "aborted") : question ? "question_unsupported" : decisions is not null ? "awaiting_approval"
                : turn is null ? "admission_unknown" : active ? "active" : outcome,
            question = question ? (JsonElement?)Safe(pending, key) : null };
        if (!active && !aborting && outcome is "error" or "insufficient-credits" or "crash-recovered")
            yield return wire.Failed(metadata, "Mobilerun reported that the turn failed.");
        else if (decisions is not null || !active && !aborting && turn is not null && outcome == "completed") yield return wire.Finished(metadata);
        else yield return wire.Incomplete(wire.Result("incomplete", metadata));

        HttpRequestMessage MessageRequest()
        {
            var body = new Dictionary<string, string> { ["sessionId"] = session, ["message"] = text! };
            if (agent is not null) body["agent"] = agent;
            if (upstreamModel is not null) body["model"] = upstreamModel;
            var outbound = Post(Chat + "message", body, key);
            outbound.Headers.Accept.Clear();
            outbound.Headers.Accept.ParseAdd("text/event-stream");
            return outbound;
        }
    }

    private static Task<JsonElement> History(HttpClient client, string session, string key, CancellationToken ct) =>
        NativeHttp.GetAsync<JsonElement>(client, $"{Chat}sessions/{session}/messages?limit=1", NativeHttp.Bearer(key), ct);

    private static IEnumerable<JsonElement> HistoryParts(JsonElement history) => Array(Property(history, "data"))
        .Where(row => String(row, "role") == "assistant").SelectMany(row => Array(Property(row, "parts")));

    private static IEnumerable<JsonElement> Pending(JsonElement history) => HistoryParts(history)
        .Where(part => String(part, "state") == "input-available" && String(part, "type") is "tool-hitl-approval" or "tool-question");

    private static string? Permission(JsonElement card) => (String(card, "type") == "tool-hitl-approval" || String(card, "toolName") == "hitl-approval")
        && String(card, "toolCallId") is { Length: > 0 and <= 200 } id
        && id == String(Property(card, "input"), "permissionID") ? id : null;

    private static bool Active(JsonElement history) => Property(Property(history, "turn"), "turnActive").ValueKind == JsonValueKind.True;
    private static string? TurnId(JsonElement history) => String(Property(Property(history, "turn"), "turnState"), "id") is { } id && Uuid(id) ? id : null;
    private static bool Uuid(string? id) => Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty;
    private static bool SameUuid(string? left, string? right) => Uuid(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static ProviderRequestException Stale() => new("The Mobilerun turn or decision is no longer current. Reconnect using its latest receipt.", 409);

    private static string? Take(Dictionary<string, JsonElement> options, string name) => !options.Remove(name, out var value) ? null
        : value.ValueKind == JsonValueKind.String && value.GetString() is { } text ? text
        : throw new ProviderRequestException($"Mobilerun {name} must be a string.", 422);

    private static HttpRequestMessage Post(string path, object payload, string key, string? idempotency = null)
    {
        var request = NativeHttp.Post(path, payload, NativeHttp.Bearer(key), EmptyHeaders, Json, "application/json");
        if (idempotency is not null) request.Headers.Add("Idempotency-Key", idempotency);
        return request;
    }

    private static async Task<HttpResponseMessage?> Open(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try { return await NativeHttp.SendAsync(client, request, ct); }
        catch (HttpRequestException ex) when (ex.StatusCode is null && !ct.IsCancellationRequested) { return null; }
    }
}
