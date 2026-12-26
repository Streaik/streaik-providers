using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.HCompany;

internal sealed partial class HCompanyProvider
{
    private static readonly HashSet<string> SessionControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "agent", "messages", "input", "stream", "store", "background", "conversation", "previous_response_id", "tools", "tool_choice",
        "session_id", "sessionId", "agent_id", "agentId", "idempotency_key", "from_index", "raw", "event", "events", "status", "metrics", "pending_tool_calls"
    };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted { Response: { } completed }) return completed;
            if (part is ResponseFailed { Response: { } failed }) return failed;
        }
        throw new IOException("HCompany did not finish the turn.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model;
        if (!IsAgent(model) || model!.Length <= 6 || model.Length > 262 || model.Any(char.IsControl))
            throw new ProviderRequestException("Select an HCompany agent model.", 422);
        var agent = model[6..];
        var key = ApiKey();
        var sessionId = ResumeSession(request, agent);
        var items = request.Input?.Items?.ToList() ?? [];
        // Tool results can follow a new user message; prior assistant output starts the replay boundary.
        var boundary = sessionId is null ? -1 : items.FindLastIndex(item => item is ResponseInputMessage { Role: ResponseRole.Assistant }
            or ResponseMcpCallItem or ResponseFunctionCallItem or ResponseReasoningItem);
        var messages = UserMessages(request, items.Skip(boundary + 1), sessionId is not null);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(30));
        var token = limit.Token;
        using var client = CreateClient(AgentsClient);
        var created = sessionId is null;
        var body = created ? CreatePayload(request, agent, messages) : null;
        var idem = created ? IdempotencyKey(request, headers) : null;
        var session = created
            ? await AgentsAsync(client, "sessions", key, token, body, idem)
            : await AgentsAsync(client, SessionPath(sessionId!), key, token);
        var upstreamId = String(session, "id");
        if (!ValidSession(upstreamId)) throw new JsonException("HCompany returned an invalid session ID.");
        if (!created)
        {
            var spec = Property(Property(session, "request"), "agent");
            var actual = spec.ValueKind == JsonValueKind.String ? spec.GetString() : String(spec, "name");
            if (sessionId != upstreamId || actual != agent) throw new ProviderRequestException("The HCompany session does not match the selected agent.", 422);
        }
        sessionId = upstreamId!;
        var path = SessionPath(sessionId);
        var wire = new AgentResponses(model, Id);
        yield return wire.Created();
        if (created)
        {
            var receipt = AgentWireMetadata.Activity(Id, ReceiptPrefix + sessionId, SessionTool,
                Element(new { session_id = sessionId, agent_id = agent, raw = Safe(session, key) }), new { agent });
            foreach (var part in wire.Tool(receipt)) yield return part;
        }

        var cursor = 0;
        var pending = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var status = Property(session, "status");
        if (status.ValueKind == JsonValueKind.String) status = Element(new { status = status.GetString() });
        var previousFinishedAt = String(session, "finished_at");
        var submitted = false;
        if (!created)
        {
            // Drain the provider's history before adding any new input; never replay its events to the caller.
            while (true)
            {
                var previous = await ChangesAsync(0);
                var oldEvents = EventRows(previous);
                if (oldEvents.GetArrayLength() == 0) break;
                foreach (var evt in oldEvents.EnumerateArray()) CapturePendingEvent(pending, evt);
                cursor += oldEvents.GetArrayLength();
                if (cursor > 100_000) throw new IOException("HCompany session event history exceeds the replay limit.");
            }
            status = await AgentsAsync(client, path + "/status", key, token);
            UpdatePending(pending, status);
            var outputs = ToolResults(items, pending);
            if (outputs.Count > 0)
            {
                await SendAgentInputAsync(client, path + "/tool_results", key, new { type = "batch", results = outputs.Values }, token);
                foreach (var call in outputs.Keys) pending.Remove(call);
                submitted = true;
            }
            if (messages.Count > 0)
            {
                await SendAgentInputAsync(client, path + "/messages", key, new { type = "batch", messages }, token);
                submitted = true;
            }
        }

        var events = new List<JsonElement>();
        var builtins = new HashSet<string>(StringComparer.Ordinal);
        JsonElement? metrics = null;
        JsonElement answer = default;
        var fresh = false;
        var eventSize = 0L;
        // A partial custom-tool batch must return the remaining calls without waiting on the agent.
        var partialBatch = submitted && pending.Count > 0 && String(status, "status") == "awaiting_tool_results";
        while (!partialBatch)
        {
            var changes = await ChangesAsync(Settled(status) ? 0 : 25);
            if (Property(changes, "metrics").ValueKind == JsonValueKind.Object) metrics = Property(changes, "metrics");
            var rows = EventRows(changes);
            cursor += rows.GetArrayLength();
            foreach (var evt in rows.EnumerateArray())
            {
                if ((eventSize += evt.GetRawText().Length) > 16 * 1024 * 1024 || events.Count >= 8192)
                    throw new IOException("HCompany turn event metadata exceeds the gateway limit.");
                var safe = Safe(evt, key);
                events.Add(safe);
                fresh = true;
                CapturePendingEvent(pending, evt);
                yield return wire.InProgress(new { session_id = sessionId, agent_id = agent, @event = safe }, includeOutput: false);

                var data = Property(evt, "data");
                var safeData = Property(safe, "data");
                if (String(evt, "type") == "MetricsUpdateEvent" && Property(data, "metrics").ValueKind == JsonValueKind.Object)
                    metrics = Property(data, "metrics");
                if (String(evt, "type") != "AgentEvent") continue;
                switch (String(data, "kind"))
                {
                    case "policy_event":
                        if (String(safeData, "reasoning_content") is { Length: > 0 } reasoning)
                        {
                            var itemId = $"rs_{sessionId}_{events.Count}";
                            var index = wire.NextIndex;
                            yield return wire.StartReasoning(itemId);
                            yield return wire.ReasoningDelta(index, reasoning, itemId);
                            foreach (var part in wire.EndReasoning(index, reasoning, itemId)) yield return part;
                        }
                        break;
                    case "tool_result":
                        var tool = Property(safeData, "tool_req");
                        if (String(tool, "id") is not { Length: > 0 } callId || !builtins.Add(callId)) break;
                        var activity = AgentWireMetadata.Activity(Id, "hcompany-tool-" + callId,
                            String(tool, "tool_name") ?? "hcompany_tool", Property(safeData, "result") is { ValueKind: not JsonValueKind.Undefined } output ? output : Element<object?>(null),
                            Property(tool, "args") is { ValueKind: not JsonValueKind.Undefined } args ? args : Element(new { }));
                        foreach (var part in wire.Tool(activity)) yield return part;
                        break;
                    case "answer_event":
                        if (Property(safeData, "answer") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } final) answer = final;
                        break;
                }
            }
            status = await AgentsAsync(client, path + "/status", key, token);
            UpdatePending(pending, status);
            if (String(status, "status") is "running" or "pending" or "queued") fresh = true;
            if (rows.GetArrayLength() > 0) continue;
            if (Settled(status))
            {
                session = await AgentsAsync(client, path, key, token);
                if (!submitted || fresh || String(session, "finished_at") != previousFinishedAt) break;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), token);
        }

        var state = String(status, "status");
        if (state == "awaiting_tool_results")
        {
            if (pending.Count == 0) throw new JsonException("HCompany is waiting for tools but returned no pending calls.");
            foreach (var (id, native) in pending)
            {
                var safe = Safe(native, key);
                var args = Property(safe, "args");
                var fun = new ResponseFunctionCallItem { Id = "fc_" + id, CallId = id,
                    Name = String(safe, "tool_name") ?? throw new JsonException("Missing HCompany tool name."),
                    Arguments = args.ValueKind == JsonValueKind.Undefined ? "{}" : args.GetRawText(), Status = "completed" };
                foreach (var part in wire.Function(fun)) yield return part;
            }
        }
        else
        {
            if (Property(session, "latest_answer") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } latest)
                answer = Safe(latest, key);
            if (answer.ValueKind != JsonValueKind.Undefined)
                foreach (var part in wire.Text(answer.ValueKind == JsonValueKind.String ? answer.GetString()! : answer.GetRawText())) yield return part;
        }

        var metadata = new { session_id = sessionId, agent_id = agent, from_index = cursor, raw = Safe(session, key), status = Safe(status, key),
            metrics = metrics is { } dataMetrics ? Safe(dataMetrics, key) : (JsonElement?)null, events, pending_tool_calls = pending.Values.Select(row => Safe(row, key)).ToArray() };
        var usage = Usage(status, metrics);
        if (state is "failed" or "timed_out" or "interrupted")
            yield return wire.Failed(metadata, ProviderErrorText.Sanitize(String(status, "error"), [key]) ?? $"HCompany session {state}.", usage);
        else yield return wire.Finished(metadata, usage);

        Task<JsonElement> ChangesAsync(int wait) => AgentsAsync(client,
            path + $"/changes?from_index={cursor}&limit=200&include_events=true&wait_for_seconds={wait}", key, token);
    }

    private static JsonElement EventRows(JsonElement value) => Property(value, "new_events") is { ValueKind: JsonValueKind.Array } array
        ? array : throw new JsonException("HCompany changes response is missing its event list.");

    private static void CapturePendingEvent(Dictionary<string, JsonElement> pending, JsonElement evt)
    {
        if (String(evt, "type") != "ActiveStateChangeEvent") return;
        var data = Property(evt, "data");
        pending.Clear();
        if (String(data, "state") == "awaiting_tool_results") AddPending(pending, Property(data, "pending_tool_calls"));
    }

    private static void UpdatePending(Dictionary<string, JsonElement> pending, JsonElement status)
    {
        if (String(status, "status") != "awaiting_tool_results") pending.Clear();
        else if (Property(status, "pending_tool_calls") is { ValueKind: JsonValueKind.Array } calls)
        {
            pending.Clear();
            AddPending(pending, calls);
        }
    }

    private static void AddPending(Dictionary<string, JsonElement> pending, JsonElement calls)
    {
        foreach (var call in Array(calls))
            if (String(call, "id") is { Length: > 0 } id) pending[id] = call;
    }

    private static Dictionary<string, JsonElement> ToolResults(IEnumerable<ResponseInputItem> items, Dictionary<string, JsonElement> pending)
    {
        var results = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in items.OfType<ResponseFunctionCallOutputItem>())
        {
            if (item.CallId is not { } id || !pending.TryGetValue(id, out var original)) continue;
            var output = item.StructuredOutput ?? ParseOutput(item.Output);
            var failed = item.Status == "failed" || Property(output, "isError").ValueKind == JsonValueKind.True || Property(output, "is_error").ValueKind == JsonValueKind.True;
            var value = failed ? Element(new { kind = "error_event", error = String(output, "error") ?? item.Output, origin = "custom_tools", tool_req = original })
                : Element(new { kind = "tool_result", tool_req = original, result = output });
            if (results.TryGetValue(id, out var previous) && !JsonElement.DeepEquals(previous, value))
                throw new ProviderRequestException("Conflicting results for an HCompany tool call.", 422);
            results[id] = value;
        }
        return results;
    }

    private static JsonElement ParseOutput(string output)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(output, Json); }
        catch (JsonException) { return Element(output); }
    }

    private static ResponseUsage? Usage(JsonElement status, JsonElement? metrics)
    {
        var rows = Array(Property(status, "usage_per_model")).ToArray();
        if (rows.Length == 0 && metrics is { } value) rows = Array(Property(value, "cost_per_model")).ToArray();
        if (rows.Length == 0) return null;
        int Count(string name) => (int)Math.Min(int.MaxValue, rows.Sum(x => (long)(Positive(x, name) ?? 0)));
        var input = Count("input_tokens");
        var output = Count("output_tokens");
        return new() { InputTokens = input, OutputTokens = output, TotalTokens = (int)Math.Min(int.MaxValue, (long)input + output),
            OutputTokensDetails = new() { ReasoningTokens = Count("reasoning_tokens") } };
    }

    private static bool Settled(JsonElement status) => String(status, "status") is "completed" or "failed" or "timed_out" or "interrupted" or "awaiting_tool_results" or "idle";
    private static bool ValidSession(string? id) => id is { Length: > 0 and <= 200 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static string SessionPath(string id) => "sessions/" + Uri.EscapeDataString(id);

    private static async Task<JsonElement> AgentsAsync(HttpClient client, string path, string key, CancellationToken ct, object? body = null, string? idem = null)
    {
        if (body is null) return await NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct);
        return await NativeHttp.PostAsync<object, JsonElement>(client, path, body, h =>
        {
            NativeHttp.Bearer(key)(h);
            if (idem is not null) h.Add("Idempotency-Key", idem);
        }, new Dictionary<string, string>(), Json, ct);
    }

    private static async Task SendAgentInputAsync(HttpClient client, string path, string key, object body, CancellationToken ct)
    {
        using var request = NativeHttp.Post(path, body, NativeHttp.Bearer(key), new Dictionary<string, string>(), Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, request, ct);
    }
}
