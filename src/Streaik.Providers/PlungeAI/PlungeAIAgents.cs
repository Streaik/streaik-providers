using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed class PlungeAIAgents(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection)
    : SessionAgentWire(Id, "PlungeAI", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    private const string Id = PlungeAIProvider.Id;
    internal const string SessionTool = "plungeai_session", ReceiptPrefix = "plungeai-session-", ApprovalPrefix = "plungeai-approval-";
    internal const string ApprovalTool = "plungeai_approval";
    internal const string ApprovalNotice = "PlungeAI is waiting for tool approval. Continue this session using /v1/responses or /api/chat.";
    private const string QuestionPrefix = "plungeai-question-";
    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();

    protected override bool IsSessionModel(string model) => PlungeAIProvider.IsAgent(model) && Identifier(PlungeAIProvider.AgentId(model));

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredKey() is not { Length: > 0 } key) yield break;
        using var client = Client();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kind in new[] { "agent", "bot" })
        {
            const int limit = 100;
            for (var offset = 0; ;)
            {
                var page = await Get(client, key, $"workflows?kind={kind}&limit={limit}&offset={offset}", ct);
                var rows = Property(page, "workflows");
                if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("PlungeAI returned an invalid saved agent list.");
                foreach (var row in rows.EnumerateArray())
                {
                    if (String(row, "kind") != kind || Property(row, "shared").ValueKind == JsonValueKind.True
                        || String(row, "id") is not { } id || !Identifier(id) || id.Contains(key, StringComparison.Ordinal) || !seen.Add(id)) continue;
                    yield return new() { Id = PlungeAIProvider.AgentModelId(id), Name = Redact(String(row, "name") ?? id, key),
                        OwnedBy = Id, Type = "language", Tags = ["agent"], Description = String(row, "description") is { } description ? Redact(description, key) : null };
                }
                if (rows.GetArrayLength() == 0 || Property(page, "has_more").ValueKind != JsonValueKind.True) break;
                offset += rows.GetArrayLength();
            }
        }
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = Key();
        var (previous, text, replies) = ReadInput(request);
        var model = request.Model!;
        var items = request.Input?.Items ?? [];
        var answers = items.Reverse().TakeWhile(item => item is not ResponseInputMessage { Role: ResponseRole.User })
            .OfType<ResponseFunctionCallOutputItem>().Where(item => item.CallId?.StartsWith(QuestionPrefix, StringComparison.Ordinal) == true).ToArray();
        if (text is not null && (replies.Length != 0 || answers.Length != 0) || replies.Length + answers.Length > 1
            || previous is null && (text is null || replies.Length != 0 || answers.Length != 0)) throw InvalidTurn();

        var options = Options(request);
        if (options.Keys.Any(name => name is not ("inputs" or "user_context"))
            || options.Values.Any(value => value.ValueKind != JsonValueKind.Object)
            || previous is not null && options.Count != 0)
            throw new ProviderRequestException("PlungeAI accepts native inputs and user_context objects only on the first turn.", 422);

        using var client = Client();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        string? execution = previous?.Session, content = null, path = null;
        var cancellable = false;
        var wire = new AgentResponses(model, Id);
        var streamed = new StringBuilder();
        var redactionTail = "";
        int? textIndex = null;
        JsonElement state;
        try
        {
            if (previous is null)
            {
                // The Agent Call door treats an unknown saved ID as a registry ID. Do not execute that fallback.
                var agent = PlungeAIProvider.AgentId(model);
                var saved = Property(await Get(client, key, "workflows/" + Uri.EscapeDataString(agent), token), "workflow");
                if (String(saved, "id") != agent || String(saved, "kind") is not ("agent" or "bot")
                    || Property(saved, "shared").ValueKind == JsonValueKind.True)
                    throw new ProviderRequestException("Select a saved PlungeAI agent or bot.", 422);
                // With a caller-chosen trace ID, cancellation is possible even before the POST returns headers.
                execution = Guid.NewGuid().ToString();
                cancellable = true;
                var body = new Dictionary<string, JsonElement>(options, StringComparer.Ordinal)
                {
                    ["agent"] = Element(agent), ["input"] = Element(text),
                    ["stream"] = Element(request.Stream == true)
                };
                using var start = NativeHttp.Post("execute", body, NativeHttp.Bearer(key),
                    new Dictionary<string, string> { ["x-trace-id"] = execution }, Json,
                    request.Stream == true ? "text/event-stream" : "application/json");
                using var response = await NativeHttp.SendAsync(client, start, token);
                var headerExecution = Header(response, "X-Execution-Id");
                if (headerExecution is not null) execution = ExecutionId(headerExecution);
                if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    yield return wire.Created();
                    var singleTask = Header(response, "x-ocean-tasks") == "1";
                    string? streamedTask = null;
                    var engineError = false;
                    await foreach (var frame in NativeHttp.ReadNamedSseAsync(response, token))
                    {
                        if (frame.Event is null) continue;
                        using var json = JsonDocument.Parse(frame.Data);
                        var data = json.RootElement;
                        if (headerExecution is null && String(data, "execution_id") is { Length: > 0 } eventExecution)
                            execution = ExecutionId(eventExecution);
                        if (singleTask && frame.Event == "token" && String(data, "task_id") is { Length: > 0 } task
                            && String(data, "delta") is { Length: > 0 } delta)
                        {
                            streamedTask ??= task;
                            if (streamedTask != task) continue;
                            if (textIndex is null)
                            {
                                textIndex = wire.NextIndex;
                                foreach (var part in wire.StartText()) yield return part;
                            }
                            var visible = StreamText(delta, key, ref redactionTail);
                            if (visible.Length > 0)
                            {
                                streamed.Append(visible);
                                yield return wire.TextDelta(textIndex.Value, visible);
                            }
                        }
                        else if (frame.Event is "workflow_started" or "heartbeat" or "task_completed")
                            yield return wire.InProgress(new { execution_id = execution, @event = frame.Event }, includeOutput: false);
                        else if (frame.Event == "workflow_error") engineError = true;
                        else if (frame.Event == "workflow_result") break;
                    }
                    path = ExecutionPath(execution);
                    state = await WaitForTurn(client, key, path, token);
                    if (engineError && Status(state) is not ("needs_input" or "needs_approval" or "failed" or "cancelled"))
                        throw new IOException("The PlungeAI engine reported a streaming failure.");
                }
                else
                {
                    var admitted = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
                    if (headerExecution is null && String(admitted, "workflow_id") is { Length: > 0 } workflow) execution = ExecutionId(workflow);
                    path = ExecutionPath(execution);
                    content = String(admitted, "content");
                    yield return wire.Created();
                    state = await WaitForTurn(client, key, path, token);
                }
            }
            else
            {
                path = ExecutionPath(execution!);
                state = await Get(client, key, path, token);
                var status = Status(state);
                if (status is "needs_approval" or "needs_input")
                {
                    if (replies.Length + answers.Length > 0 || text is not null)
                    {
                        var action = ActionFor(state, execution!, key);
                        if (action is null || !previous.Active || previous.Cursor != action.Id
                            || previous.Run != await ConversationTail(client, key, path, token)) throw InvalidTurn();
                        var body = Continuation(action, text, replies, answers);
                        cancellable = true;
                        state = await Post(client, key, path + "/continue", body, token);
                        content = String(state, "content");
                    }
                }
                else
                {
                    if (status is not ("completed" or "incomplete") || previous.Active || text is null || replies.Length + answers.Length != 0)
                        throw InvalidTurn();
                    cancellable = true;
                    state = await Post(client, key, path + "/followup", new { text }, token);
                    if (Property(state, "queued").ValueKind == JsonValueKind.True)
                        throw new ProviderRequestException("PlungeAI queued the follow-up on an already running execution.", 409);
                    content = String(state, "content");
                }
                yield return wire.Created();
                if (Status(state) == "running") state = await WaitForTurn(client, key, path, token);
            }

            // A pause is a terminal state for this HTTP turn, not a cancellation of the upstream execution.
            cancellable = false;
            var terminal = Status(state);
            var waiting = terminal is "needs_approval" or "needs_input";
            if (content is null && previous is null && terminal is ("completed" or "incomplete" or "needs_approval" or "needs_input"))
                content = String(await Get(client, key, path + "/output", token), "content");
            if (content is not null) content = Redact(content, key);
            if (textIndex is { } index)
            {
                // Stored output is authoritative. Do not mix in tokens from another task or repeat the answer.
                var live = streamed.ToString();
                var final = content ?? live + redactionTail;
                if (final.Length > live.Length && final.StartsWith(live, StringComparison.Ordinal))
                    yield return wire.TextDelta(index, final[live.Length..]);
                foreach (var part in wire.EndText(index, final)) yield return part;
            }
            else if (!string.IsNullOrEmpty(content))
                foreach (var part in wire.Text(content)) yield return part;

            var metadata = new { execution_id = Redact(execution!, key), status = terminal };
            if (terminal is "completed" or "incomplete" || waiting)
            {
                var action = waiting ? ActionFor(state, execution!, key) : null;
                var tail = action is null ? null : await ConversationTail(client, key, path, token);
                var receipt = Receipt(execution!, action?.Id, waiting, run: tail, model: model).Item;
                foreach (var part in wire.Tool(receipt)) yield return part;
                if (action is not null)
                    foreach (var part in Pending(wire, action)) yield return part;
                else if (waiting)
                    foreach (var part in wire.Text("PlungeAI is waiting for input that must be supplied in PlungeAI.")) yield return part;
                if (terminal == "completed") yield return wire.Finished(metadata);
                else
                {
                    var result = wire.Result("incomplete", metadata);
                    result.IncompleteDetails = Element(new { reason = waiting ? "requires_action" : "provider_incomplete" });
                    yield return wire.Incomplete(result);
                }
            }
            else if (terminal is "failed" or "cancelled")
                yield return wire.Failed(metadata, Redact(String(state, "error_message") ?? $"PlungeAI execution {terminal}.", key));
            else throw new JsonException("PlungeAI returned an unknown execution state.");
        }
        finally
        {
            if (cancellable && token.IsCancellationRequested && execution is not null)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await Post(client, key, ExecutionPath(execution) + "/cancel", new { }, cleanup.Token); }
                catch (Exception ex) when (ex is HttpRequestException or ProviderRequestException or IOException or OperationCanceledException or JsonException) { }
            }
        }
    }

    private sealed record PendingAction(string Id, bool Approval, string Text, JsonElement Detail);

    private static string StreamText(string delta, string key, ref string tail)
    {
        var visible = Redact(tail + delta, key);
        var keep = Math.Min(visible.Length, key.Length - 1);
        while (keep > 0 && !visible.AsSpan(visible.Length - keep).SequenceEqual(key.AsSpan(0, keep))) keep--;
        tail = visible[(visible.Length - keep)..];
        return visible[..(visible.Length - keep)];
    }

    private static PendingAction? ActionFor(JsonElement state, string execution, string key)
    {
        var continuation = Property(state, "continuation");
        var approval = Status(state) == "needs_approval" && String(continuation, "status") == "needs_approval";
        var question = Status(state) == "needs_input" && String(continuation, "status") == "question" ? String(continuation, "question") : null;
        var detail = Property(continuation, "pending_action");
        var text = approval ? String(detail, "summary") : question;
        if (string.IsNullOrWhiteSpace(text)) return null;
        // A receipt binds the client's decision to the exact pending action, not just the execution ID.
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { execution, continuation }, Json)));
        return new((approval ? ApprovalPrefix : QuestionPrefix) + hash, approval, Redact(text, key), approval ? Safe(detail, key) : default);
    }

    private static object Continuation(PendingAction action, string? text, ResponseMcpApprovalResponseItem[] replies, ResponseFunctionCallOutputItem[] answers)
    {
        if (action.Approval && replies is [var reply] && reply.ApprovalRequestId == action.Id && reply.Approve is { } approved)
            return approved ? new { approve = true, allow_scope = "once" } : new { answer = "No. Do not perform the requested action." };
        if (replies.Length != 0 || action.Approval && answers.Length != 0) throw InvalidTurn();
        if (!action.Approval && answers is [var submitted] && submitted.CallId == action.Id && submitted.Output is { } output)
        {
            JsonElement result;
            try { result = JsonSerializer.Deserialize<JsonElement>(output); }
            catch (JsonException) { throw InvalidTurn(); }
            text = String(result, "action") switch
            {
                "accept" => String(Property(result, "content"), "answer"),
                "decline" or "cancel" => "I decline to answer this question.",
                _ => throw InvalidTurn()
            };
        }
        else if (answers.Length != 0) throw InvalidTurn();
        if (string.IsNullOrWhiteSpace(text) || text.Length > 65_536) throw InvalidTurn();
        // Plain text is an answer or redirection; it is never promoted into approval.
        return new { answer = text };
    }

    private static IEnumerable<ResponseStreamPart> Pending(AgentResponses wire, PendingAction action) => action.Approval
        ? wire.Approval(new() { Id = action.Id, ServerLabel = Id, Name = ApprovalTool, Arguments = action.Detail.GetRawText() })
        : wire.Function(new() { Id = "fc_" + action.Id, CallId = action.Id, Name = EchoProvider.InputRequiredTool, Status = "completed",
            Arguments = Element(new { mode = "form", message = action.Text, requestedSchema = new
            { type = "object", properties = new { answer = new { type = "string", title = "Answer" } }, required = new[] { "answer" } } }).GetRawText() });

    private static async Task<string?> ConversationTail(HttpClient client, string key, string path, CancellationToken ct)
        => String(Array(Property(await Get(client, key, path + "/conversation", ct), "messages")).LastOrDefault(), "id");

    private static async Task<JsonElement> WaitForTurn(HttpClient client, string key, string path, CancellationToken ct)
    {
        while (true)
        {
            var state = await Get(client, key, path, ct);
            if (Status(state) != "running") return state;
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
    }

    private static string? Status(JsonElement response) => String(response, "status");
    private static string? Header(HttpResponseMessage response, string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    private static string ExecutionId(string id) => Identifier(id) ? id : throw new JsonException("PlungeAI returned an invalid execution identifier.");
    private static string ExecutionPath(string id) => "executions/" + Uri.EscapeDataString(id);
    private static Task<JsonElement> Get(HttpClient client, string key, string path, CancellationToken ct)
        => NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct, Json);
    private static Task<JsonElement> Post(HttpClient client, string key, string path, object body, CancellationToken ct)
        => NativeHttp.PostAsync<object, JsonElement>(client, path, body, NativeHttp.Bearer(key), EmptyHeaders, Json, ct);
    private static ProviderRequestException InvalidTurn() => new("Provide a new PlungeAI message or a matching response to the pending action.", 422);
}
