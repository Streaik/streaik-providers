using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SandBaseProvider
{
    private static readonly HashSet<string> SessionControls = new(StringComparer.OrdinalIgnoreCase)
        { "agent", "model", "stream", "headers", "authorization", "api_key", "events" };

    private async IAsyncEnumerable<ResponseStreamPart> AgentTurnAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model!;
        var agent = Segment(model[AgentPrefix.Length..]);
        if (request.Tools?.Count > 0) throw new ProviderRequestException("SandBase agents run their own tools.", 422);
        if (request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(m => m.Role == ResponseRole.User)?.Content.Parts
            ?.Any(part => part is not InputTextPart) == true)
            throw new ProviderRequestException("SandBase agent turns accept text only.", 422);
        var prompt = AgentResponses.LatestText(request) ?? request.Instructions;
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("SandBase agents require a user message.");

        var options = AgentWireMetadata.ScopedOptions(request, Id, SessionControls);
        var previous = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "session_id");
        var explicitSession = ReadSession("session_id");
        var alias = ReadSession("sessionId");
        var recorded = String(previous, "session_id");
        if (explicitSession is not null && alias is not null && explicitSession != alias
            || recorded is not null && (String(previous, "agent_id") != agent || (explicitSession ?? alias) is { } supplied && supplied != recorded))
            throw new ProviderRequestException("SandBase session conflicts with the supplied receipt or agent.", 422);
        if (options.Remove("session_metadata", out var details)) options["metadata"] = details;

        var key = ApiKey();
        var auth = Bearer(key);
        using var client = CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var session = explicitSession ?? alias ?? recorded;
        JsonElement snapshot;
        if (session is null)
        {
            options["agent"] = Value(agent);
            snapshot = await Post("sessions", options);
            session = Segment(String(snapshot, "id"));
        }
        else
        {
            session = Segment(session);
            snapshot = await Get($"sessions/{session}");
            if (!agent.Equals(String(snapshot, "agent_id") ?? String(snapshot, "agent") ?? String(Property(snapshot, "agent"), "id"), StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("The SandBase session belongs to a different agent.", 422);
        }

        var wire = new AgentResponses(model, Id);
        var receiptId = ReceiptPrefix + Guid.NewGuid().ToString("N");
        yield return wire.Created();
        var receipt = wire.StartTool(SessionReceipt());
        yield return receipt;
        var eventsPath = $"sessions/{session}/events";
        var sent = await Post(eventsPath, new { events = new[] { new { type = "user.message", content = new[] { new { type = "text", text = prompt } } } } });
        var marker = Array(Property(sent, "data")).Select(item => String(item, "id")).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id))
            ?? throw new JsonException("SandBase did not return the user event ID.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var native = new List<JsonElement>();
        var tools = new Dictionary<string, (int Index, ResponseMcpCallItem Item, JsonElement Use)>(StringComparer.Ordinal);
        JsonElement terminal = default, error = default;
        long tokensIn = 0, tokensOut = 0;
        var hasUsage = false;
        await foreach (var upstream in TurnEventsAsync(client, auth, eventsPath, marker, stream, token))
        {
            if (String(upstream, "id") is { } eventId && !seen.Add(eventId)) continue;
            if (native.Count >= 1024) throw new IOException("SandBase exceeded the turn event limit.");
            var safe = Safe(upstream);
            native.Add(safe);
            AddTokens("tokens_in", ref tokensIn);
            AddTokens("tokens_out", ref tokensOut);
            var type = String(safe, "type");
            var content = Property(safe, "content");
            switch (type)
            {
                case "agent.message":
                    var message = content.ValueKind == JsonValueKind.String ? content.GetString()
                        : string.Join('\n', Array(content).Where(p => String(p, "type") == "text").Select(p => String(p, "text")));
                    if (!string.IsNullOrEmpty(message)) foreach (var part in wire.Text(message)) yield return part;
                    break;
                case "agent.tool_use":
                case "agent.mcp_tool_use":
                    var toolId = String(upstream, "id");
                    if (toolId is null || tools.ContainsKey(toolId)) break;
                    var use = content.ValueKind == JsonValueKind.Object ? content : safe;
                    var name = String(use, "name") ?? String(safe, "name") ?? "sandbase_tool";
                    var args = Property(use, "input");
                    var activity = AgentWireMetadata.Activity(Id, $"sandbase-tool-{Guid.NewGuid():N}", name,
                        Value(new { raw = safe }), args.ValueKind == JsonValueKind.Undefined ? new { } : args);
                    var start = wire.StartTool(activity);
                    tools.Add(toolId, (start.OutputIndex, activity, safe));
                    yield return start;
                    break;
                case "agent.tool_result":
                case "agent.mcp_tool_result":
                    var useId = String(upstream, "tool_use_id") ?? String(upstream, "mcp_tool_use_id");
                    if (useId is null) break;
                    var failed = Property(safe, "is_error").ValueKind == JsonValueKind.True;
                    var output = Value(new { content = content.ValueKind == JsonValueKind.Undefined ? safe : content, raw = safe });
                    if (tools.Remove(useId, out var started))
                    {
                        var result = Value(new { content = content.ValueKind == JsonValueKind.Undefined ? safe : content, raw = safe, toolUse = started.Use });
                        started.Item.Status = failed ? "failed" : "completed";
                        if (failed) started.Item.Error = result;
                        else started.Item.Output = result;
                        yield return wire.EndTool(started.Index, started.Item);
                    }
                    else foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"sandbase-tool-{Guid.NewGuid():N}",
                        String(safe, "name") ?? "sandbase_tool", output, failed: failed))) yield return part;
                    break;
                case "session.error": error = safe; break;
                case "session.status_idle":
                case "session.status_terminated": terminal = safe; break;
            }
            if (terminal.ValueKind != JsonValueKind.Undefined) break;

            void AddTokens(string field, ref long total)
            {
                if (Property(safe, field) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) && count >= 0)
                { total += count; hasUsage = true; }
            }
        }

        foreach (var pending in tools.Values)
        {
            pending.Item.Status = "incomplete";
            pending.Item.Output = Value(new { raw = pending.Use });
            yield return wire.EndTool(pending.Index, pending.Item);
        }
        snapshot = await Get($"sessions/{session}");
        yield return wire.EndTool(receipt.OutputIndex, SessionReceipt());
        var metadata = new Dictionary<string, JsonElement> { [Id] = Value(new { session_id = session, agent_id = agent, session = Safe(snapshot),
            send = Safe(sent), events = native, terminal = OrNull(terminal), error = OrNull(error) }) };
        var usage = hasUsage ? new ResponseUsage { InputTokens = (int)Math.Min(int.MaxValue, tokensIn), OutputTokens = (int)Math.Min(int.MaxValue, tokensOut),
            TotalTokens = (int)Math.Min(int.MaxValue, tokensIn + tokensOut) } : null;
        if (error.ValueKind != JsonValueKind.Undefined || String(terminal, "type") == "session.status_terminated"
            || String(Property(terminal, "stop_reason"), "type") == "retries_exhausted")
            yield return wire.Failed(metadata, String(Property(error, "error"), "message") ?? "SandBase agent turn failed.", usage);
        else yield return wire.Finished(metadata, usage);

        string? ReadSession(string field) => options.Remove(field, out var value) ? Segment(value.ValueKind == JsonValueKind.String ? value.GetString() : null) : null;
        JsonElement Safe(JsonElement value) => NativeMediaOptions.SafeResult(value, key);
        static JsonElement? OrNull(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? null : value;
        Task<JsonElement> Get(string path) => NativeHttp.GetAsync<JsonElement>(client, path, auth, token, Json);
        Task<JsonElement> Post(string path, object payload) => NativeHttp.PostAsync<object, JsonElement>(client, path, payload, auth, headers, Json, token);
        ResponseMcpCallItem SessionReceipt() => AgentWireMetadata.Activity(Id, receiptId, SessionTool,
            Value(new { session_id = session, agent_id = agent, session = Safe(snapshot) }), new { agent, session_id = session });
    }

    private static async IAsyncEnumerable<JsonElement> TurnEventsAsync(HttpClient client, Action<System.Net.Http.Headers.HttpRequestHeaders> auth,
        string path, string marker, bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        if (stream)
        {
            using var sse = CancellationTokenSource.CreateLinkedTokenSource(ct);
            sse.CancelAfter(TimeSpan.FromSeconds(90));
            using var request = new HttpRequestMessage(HttpMethod.Get, path + "/stream");
            request.Headers.Accept.ParseAdd("text/event-stream");
            auth(request.Headers);
            using var response = await TryStreamAsync();
            if (response?.IsSuccessStatusCode == true && response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                await using var body = await response.Content.ReadAsStreamAsync(sse.Token);
                await using var reader = SseParser.Create(body).EnumerateAsync(sse.Token).GetAsyncEnumerator(sse.Token);
                var after = false;
                while (await NextAsync())
                {
                    var frame = reader.Current.Data;
                    if (string.IsNullOrWhiteSpace(frame) || frame == "[DONE]") continue;
                    JsonElement item;
                    try { item = JsonSerializer.Deserialize<JsonElement>(frame, Json); }
                    catch (JsonException) { continue; } // The persisted event listing reconciles a damaged stream.
                    if (!after) { after = String(item, "id") == marker; continue; }
                    yield return CheckTurn(item);
                    if (Terminal(item)) yield break;
                }

                async Task<bool> NextAsync()
                {
                    try { return await reader.MoveNextAsync(); }
                    catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException or OperationCanceledException) { return false; }
                }
            }
            async Task<HttpResponseMessage?> TryStreamAsync()
            {
                try { return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, sse.Token); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException or OperationCanceledException) { return null; }
            }
        }

        while (true)
        {
            var after = false;
            await foreach (var item in PagesAsync(client, auth, path, optional: false, ct))
            {
                if (!after) { after = String(item, "id") == marker; continue; }
                yield return CheckTurn(item);
                if (Terminal(item)) yield break;
            }
            await Task.Delay(250, ct);
        }

        JsonElement CheckTurn(JsonElement item) => String(item, "type") == "user.message" && String(item, "id") != marker
            ? throw new ProviderRequestException("Another SandBase turn started before this turn completed.", 409) : item;
        static bool Terminal(JsonElement item) => String(item, "type") is "session.status_idle" or "session.status_terminated";
    }
}
