using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class XpanderRegistration
{
    public static IServiceCollection AddXpander(this IServiceCollection services) => XpanderProvider.Register(services);
}

internal sealed partial class XpanderProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "xpander.ai", "xpander_session", "mcp_xpander_session_", clients, credentials, protection)
{
    internal const string Id = "xpander";
    private const string QuestionPrefix = "xpander-question-";
    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();
    internal static IServiceCollection Register(IServiceCollection services) => Register<XpanderProvider>(services, Id, "https://api.xpander.ai/");
    protected override bool IsSessionModel(string model) => Identifier(model);
    protected override bool RevealSessionId => false;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredKey() is not { Length: > 0 } key) yield break;
        using var client = Client();
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (var page = 1; ; page++)
        {
            var url = $"v1/agents?page={page.ToString(CultureInfo.InvariantCulture)}&per_page=50";
            var result = await NativeHttp.GetAsync<JsonElement>(client, url, Authenticate(key), ct);
            var rows = Property(result, "items");
            if (rows.ValueKind != JsonValueKind.Array || Number(result, "page") != page || Number(result, "total_pages") is not { } last || last > 10000)
                throw new JsonException("xpander returned an invalid agent listing page.");
            foreach (var row in Array(rows))
            {
                var agent = String(row, "id");
                if (!Identifier(agent) || agent == "omni" || agent!.Contains(key, StringComparison.Ordinal) || String(row, "status") != "ACTIVE"
                    || IsFalse(row, "developer_access") || IsFalse(row, "discoverable") || String(row, "type") == "orchestration" || !seen.Add(agent)) continue;
                yield return new() { Id = agent, Name = Redact(String(row, "name") ?? agent, key), OwnedBy = Id, Type = "language", Tags = ["agent"],
                    Description = String(row, "description") is { } description ? Redact(description, key) : null, Created = ProviderModelJson.ReadCreated(row) };
            }
            if (page >= last || rows.GetArrayLength() == 0) yield break;
        }
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (previous, text, approvals) = ReadInput(request);
        var options = Options(request);
        if (options.Keys.Any(key => key is not ("version" or "sub_tasks" or "session_reference")))
            throw new ProviderRequestException("Unsupported xpander conversation option.", 422);
        var agent = request.Model!;
        if (agent == "omni") throw new ProviderRequestException("Select an xpander agent ID from discovery.", 422);
        if (request.PreviousResponseId is not null)
            throw new ProviderRequestException("Replay the protected xpander session receipt instead of a response ID.", 422);
        if (options.TryGetValue("session_reference", out var reference))
        {
            if (previous is not null || reference.ValueKind != JsonValueKind.String) throw new ProviderRequestException("Invalid xpander session reference.", 422);
            previous = ReadReference(reference.GetString()!, agent);
            if (previous.Active) text = null; // An explicit active reference only requests read-only recovery.
        }
        if (approvals.Length != 0) throw new ProviderRequestException("xpander approvals are not enabled.", 422);
        var answers = request.Input?.Items?.Reverse().TakeWhile(item => item is not ResponseInputMessage { Role: ResponseRole.User })
            .OfType<ResponseFunctionCallOutputItem>().Where(item => item.CallId?.StartsWith(QuestionPrefix, StringComparison.Ordinal) == true).ToArray() ?? [];
        if (answers.Length > 1 || answers.Length == 1 && (previous?.Active != true || text is not null))
            throw new ProviderRequestException("Provide a single pending xpander answer and its protected receipt.", 422);
        if (previous is null && text is null) throw new ProviderRequestException("xpander requires a new user turn or a protected receipt.", 422);

        var key = Key();
        using var client = Client();
        var wire = new AgentResponses(agent, Id);
        var session = previous?.Session;
        var path = Conversations(agent);
        if (previous is not null && answers.Length == 0 && (previous.Active || text is null))
        {
            yield return wire.Created();
            var snapshot = await ReadConversationAsync(client, agent, previous.Session, key, ct);
            foreach (var part in Recover(wire, agent, previous.Session, previous.Run, previous.Cursor, snapshot, key)) yield return part;
            yield break;
        }

        object payload;
        var answering = answers.Length == 1;
        if (answering)
        {
            var snapshot = await ReadConversationAsync(client, agent, previous!.Session, key, ct);
            payload = ReadAnswers(previous, answers[0], snapshot, key);
            path += $"/{Uri.EscapeDataString(previous.Session)}/answers";
        }
        else
        {
            if (previous is not null)
            {
                var state = await ReadRunStateAsync(client, agent, previous.Session, key, ct);
                if (Property(state, "is_running").ValueKind != JsonValueKind.False || String(state, "execution_status") is "paused" or "pending" or "executing")
                    throw new ProviderRequestException("The xpander conversation still has a running or paused turn. Recover it before sending a new message.", 409);
            }
            path += "/invoke/stream";
            payload = session is null ? new { input = new { text } } : new { id = session, input = new { text } };
        }
        path += Query(options, answering);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        using var outbound = NativeHttp.Post(path, payload, Authenticate(key), EmptyHeaders, Json, "text/event-stream");
        var earlyCheckpoint = request.Stream == true && session is not null;
        if (earlyCheckpoint)
        {
            // A dropped continuation can be ambiguous before task_created. Publish a read-only checkpoint first.
            yield return wire.Created();
            foreach (var part in wire.Tool(Receipt(session!, null, true, model: agent, state: Unacknowledged()).Item)) yield return part;
        }
        using var response = await SubmitAsync(client, outbound, deadline.Token, ct);
        if (!earlyCheckpoint) yield return wire.Created();
        if (response is null)
        {
            if (session is not null && !earlyCheckpoint)
                foreach (var part in wire.Tool(Receipt(session, null, true, model: agent, state: Unacknowledged()).Item)) yield return part;
            yield return wire.Incomplete(wire.Result("incomplete", new { status = "interrupted" }));
            yield break;
        }

        var turn = new TurnOutput(wire);
        string? cursor = null, run = null;
        var acknowledged = false;
        if (answering && response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            // The documented JSON example is a conversation record; verify its ID before reading state.
            var record = await NativeHttp.ReadAsync<JsonElement>(response, Json, deadline.Token);
            if (String(record, "id") != session || String(record, "agent_id") != agent)
                throw new JsonException("xpander returned a different conversation after answering.");
            var snapshot = await ReadConversationAsync(client, agent, session!, key, ct);
            foreach (var part in Recover(wire, agent, session!, previous!.Run, previous.Cursor, snapshot, key)) yield return part;
            yield break;
        }

        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            await using var frames = NativeHttp.ReadSseFramesAsync(response, deadline.Token, dispatchTrailingFrame: false).GetAsyncEnumerator();
            while (await NextFrameAsync(frames, ct))
            {
                var frame = frames.Current;
                if (frame.Data == "[DONE]") break;
                using var document = ParseFrame(frame.Data);
                if (document is null) break;
                var entry = document.RootElement;
                var type = String(entry, "type") ?? frame.Event;
                var data = Property(entry, "data");
                if (data.ValueKind == JsonValueKind.Undefined && frame.Event is not null) data = entry;
                var envelopeId = String(entry, "task_id");
                if (type == "task_created")
                {
                    var created = String(data, "id"); // This is the conversation record, not a child task.
                    if (!Identifier(created) || created!.Contains(key, StringComparison.Ordinal) || session is not null && created != session
                        || envelopeId is not null && envelopeId != created || String(data, "agent_id") is { } owner && owner != agent)
                        throw new JsonException("xpander returned a different or invalid conversation record.");
                    session = created;
                    acknowledged = true;
                    cursor = Cursor(frame.Id);
                    foreach (var part in wire.Tool(Receipt(session, cursor, true, model: agent).Item)) yield return part;
                    continue;
                }
                if (session is null || (!acknowledged && !answering)) continue;
                if (envelopeId is not null && envelopeId != session || String(data, "conversation_id") is { } eventSession && eventSession != session) continue;
                if (Cursor(frame.Id) is { } validCursor) cursor = validCursor;

                if (type == "turn_started" && Number(data, "turn") is > 0 and var started)
                {
                    run = started.ToString(CultureInfo.InvariantCulture);
                    foreach (var part in wire.Tool(Receipt(session, cursor, true, run: run, model: agent).Item)) yield return part;
                }
                else if (type == "chunk" && data.ValueKind == JsonValueKind.String)
                {
                    foreach (var part in turn.Append(Redact(data.GetString()!, key))) yield return part;
                }
                else if (type is "tool_call_request" or "tool_call_result" && data.ValueKind == JsonValueKind.Object)
                {
                    foreach (var part in turn.Flush()) yield return part;
                    foreach (var part in wire.Tool(Activity(type, data, key))) yield return part;
                }
                else if (type == "turn_finished")
                {
                    var endedTurn = Number(data, "turn")?.ToString(CultureInfo.InvariantCulture);
                    if (run is not null && endedTurn is not null && run != endedTurn) continue;
                    run ??= endedTurn;
                    if (Property(data, "awaiting_input").ValueKind == JsonValueKind.True || String(data, "status") == "paused")
                    {
                        foreach (var part in turn.End(String(data, "result"), key)) yield return part;
                        var snapshot = await ReadConversationAsync(client, agent, session, key, ct);
                        foreach (var part in Recover(wire, agent, session, run, cursor, snapshot, key, showOutput: false)) yield return part;
                        yield break;
                    }
                    foreach (var part in turn.End(String(data, "result"), key)) yield return part;
                    foreach (var part in Final(wire, agent, session, run, cursor, String(data, "status"), TerminalMetadata(data, key))) yield return part;
                    yield break;
                }
            }
        }
        foreach (var part in turn.Flush()) yield return part;
        if (session is not null)
            foreach (var part in wire.Tool(Receipt(session, cursor, true, run: run, model: agent,
                         state: acknowledged || run is not null ? null : Unacknowledged()).Item)) yield return part;
        yield return wire.Incomplete(wire.Result("incomplete", new { status = "interrupted" }));
    }

    private IEnumerable<ResponseStreamPart> Recover(AgentResponses wire, string agent, string session, string? run, string? cursor,
        JsonElement snapshot, string key, bool showOutput = true)
    {
        var execution = Property(snapshot, "execution");
        var status = String(execution, "status");
        var latest = LatestActivity(snapshot).ToArray();
        if (showOutput)
        {
            foreach (var entry in latest.Where(item => String(item, "tool_name") is not null && String(item, "id") is not null))
                foreach (var part in wire.Tool(Activity("tool_call", entry, key))) yield return part;
            if (status is "completed" or "stopped" or "failed" or "error" && String(execution, "result") is { Length: > 0 } text)
                foreach (var part in wire.Text(Redact(text, key))) yield return part;
        }
        if (status == "paused" && PendingQuestion(latest, agent, key) is { } pending)
        {
            var call = QuestionPrefix + Guid.NewGuid().ToString("N");
            foreach (var part in wire.Tool(Receipt(session, cursor, true, run: run, model: agent,
                         state: Element(new { call_id = call, decision_id = pending.Id })).Item)) yield return part;
            foreach (var part in wire.Function(new() { Id = "fc_" + call, CallId = call, Name = EchoProvider.InputRequiredTool,
                         Arguments = pending.Schema.GetRawText(), Status = "completed" })) yield return part;
            yield return wire.Finished(new { status });
            yield break;
        }
        // The root usage is a conversation rollup including sub-executions. Recovery never meters a turn.
        foreach (var part in Final(wire, agent, session, run, cursor, status, new { status, recovered = true })) yield return part;
    }

    private IEnumerable<ResponseStreamPart> Final(AgentResponses wire, string agent, string session, string? run, string? cursor, string? status, object metadata)
    {
        var active = status is not ("completed" or "error" or "failed" or "stopped");
        foreach (var part in wire.Tool(Receipt(session, cursor, active, run: run, model: agent).Item)) yield return part;
        if (status == "completed") yield return wire.Finished(metadata);
        else if (status is "error" or "failed") yield return wire.Failed(metadata, "xpander reported a failed turn.");
        else yield return wire.Incomplete(wire.Result("incomplete", metadata));
    }

    internal async Task<bool> CancelAsync(string token, string agent, CancellationToken ct)
    {
        var receipt = ReadReference(token, agent);
        if (!receipt.Active || receipt.State is { } checkpoint && Property(checkpoint, "unacknowledged").ValueKind == JsonValueKind.True) return false;
        var key = Key();
        using var client = Client();
        var state = await ReadRunStateAsync(client, agent, receipt.Session, key, ct);
        if (Property(state, "is_running").ValueKind != JsonValueKind.True) return false;
        var stop = await NativeHttp.PostAsync<object, JsonElement>(client, $"{Conversations(agent)}/{Uri.EscapeDataString(receipt.Session)}/stop",
            new { clear_queue = false }, Authenticate(key), EmptyHeaders, Json, ct);
        return Property(stop, "stopped").ValueKind == JsonValueKind.True;
    }

    private static async Task<JsonElement> ReadRunStateAsync(HttpClient client, string agent, string session, string key, CancellationToken ct)
    {
        var state = await NativeHttp.GetAsync<JsonElement>(client, $"{Conversations(agent)}/{Uri.EscapeDataString(session)}/run-state", Authenticate(key), ct);
        if (String(state, "conversation_id") != session) throw new JsonException("xpander returned a different run state.");
        return state;
    }

    private static async Task<JsonElement> ReadConversationAsync(HttpClient client, string agent, string session, string key, CancellationToken ct)
    {
        var snapshot = await NativeHttp.GetAsync<JsonElement>(client, $"{Conversations(agent)}/{Uri.EscapeDataString(session)}", Authenticate(key), ct);
        var execution = Property(snapshot, "execution");
        if (String(snapshot, "conversation_id") != session || String(execution, "agent_id") is { } owner && owner != agent
            || String(execution, "id") is { } record && record != session)
            throw new JsonException("xpander returned a different conversation.");
        return snapshot;
    }

    private static IEnumerable<JsonElement> LatestActivity(JsonElement snapshot)
    {
        var activity = Property(snapshot, "activity");
        var messages = Array(activity.ValueKind == JsonValueKind.Array ? activity : Property(activity, "messages")).ToArray();
        var start = System.Array.FindLastIndex(messages, entry => String(entry, "role") == "user" && String(entry, "id") is not null);
        return start < 0 ? [] : messages.Skip(start + 1);
    }

    private static string Conversations(string agent) => $"v1/agents/{Uri.EscapeDataString(agent)}/conversations";
    private static Action<HttpRequestHeaders> Authenticate(string key) => headers => headers.Add("x-api-key", key);
    private static string? Cursor(string? id) => id is { Length: > 0 and <= 200 } && !id.Any(char.IsControl) ? id : null;
    private static JsonElement Unacknowledged() => Element(new { unacknowledged = true });

    private static string Query(Dictionary<string, JsonElement> options, bool answering)
    {
        var query = new List<string>();
        if (options.TryGetValue("version", out var version))
        {
            if (version.ValueKind != JsonValueKind.String || version.GetString() is not { Length: > 0 and <= 100 } value)
                throw new ProviderRequestException("Invalid xpander agent version.", 422);
            query.Add($"version={Uri.EscapeDataString(value)}");
        }
        if (options.TryGetValue("sub_tasks", out var mode))
        {
            if (answering || mode.ValueKind != JsonValueKind.String || mode.GetString() is not ("sync" or "async" or "auto"))
                throw new ProviderRequestException("Invalid xpander sub-task mode for this operation.", 422);
            query.Add($"sub_tasks={mode.GetString()}");
        }
        return query.Count == 0 ? "" : "?" + string.Join('&', query);
    }

    private static ResponseMcpCallItem Activity(string type, JsonElement data, string key)
        => AgentWireMetadata.Activity(Id, $"mcp_xpander_activity_{Guid.NewGuid():N}", type, Safe(data, key));

    private static object TerminalMetadata(JsonElement data, string key) => new
    {
        status = String(data, "status"), turn = Number(data, "turn"),
        result = String(data, "result") is { } text ? Redact(text, key) : null
    };

    private static async Task<bool> NextFrameAsync<T>(IAsyncEnumerator<T> stream, CancellationToken ct)
    {
        try { return await ReadNextAsync(stream, ct); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or OperationCanceledException) { return false; }
    }

    private static JsonDocument? ParseFrame(string data)
    {
        try { return JsonDocument.Parse(data); }
        catch (JsonException) { return null; }
    }

    private static async Task<HttpResponseMessage?> SubmitAsync(HttpClient client, HttpRequestMessage request, CancellationToken deadline, CancellationToken ct)
    {
        try { return await NativeHttp.SendAsync(client, request, deadline, errorText: body => String(body, "detail")); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException { StatusCode: null } or IOException or OperationCanceledException)
        { return null; }
    }

    private sealed class TurnOutput(AgentResponses wire)
    {
        private readonly StringBuilder all = new();
        private readonly StringBuilder segment = new();
        private string item = "";
        private int index;

        internal IEnumerable<ResponseStreamPart> Append(string text)
        {
            if (text.Length == 0) yield break;
            if (all.Length + text.Length > 4 * 1024 * 1024) throw new JsonException("xpander turn exceeds the output limit.");
            if (segment.Length == 0)
            {
                index = wire.NextIndex;
                item = $"msg_{Guid.NewGuid():N}";
                foreach (var part in wire.StartText(item)) yield return part;
            }
            segment.Append(text);
            all.Append(text);
            yield return wire.TextDelta(index, text, item);
        }

        internal IEnumerable<ResponseStreamPart> Flush()
        {
            if (segment.Length == 0) yield break;
            foreach (var part in wire.EndText(index, segment.ToString(), itemId: item)) yield return part;
            segment.Clear();
        }

        internal IEnumerable<ResponseStreamPart> End(string? text, string key)
        {
            if (text is not null && Redact(text, key) is { } reply && reply.StartsWith(all.ToString(), StringComparison.Ordinal))
                foreach (var part in Append(reply[all.Length..])) yield return part;
            foreach (var part in Flush()) yield return part;
        }
    }
}
