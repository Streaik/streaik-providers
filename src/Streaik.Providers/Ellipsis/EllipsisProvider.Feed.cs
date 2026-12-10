using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class EllipsisProvider
{
    private static async IAsyncEnumerable<JsonElement> SocketFrames(HttpClient client, string key, string path, long sequence,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        var uri = new UriBuilder(new Uri(client.BaseAddress!, path + "/stream"))
        { Scheme = "wss", Query = sequence > 0 ? $"protocol=6&after_seq={sequence}" : "protocol=6" }.Uri;
        if (!await Connect()) yield break;
        var bytes = new byte[8192];
        while (socket.State == WebSocketState.Open)
        {
            var frame = await Read();
            if (frame.ValueKind == JsonValueKind.Undefined) yield break;
            yield return frame;
        }

        async Task<bool> Connect()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try { await socket.ConnectAsync(uri, client, timeout.Token); return true; }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is WebSocketException or HttpRequestException or OperationCanceledException) { return false; }
        }

        async Task<JsonElement> Read()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var message = new MemoryStream();
                while (true)
                {
                    var frame = await socket.ReceiveAsync(bytes.AsMemory(), timeout.Token);
                    if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > 2 * 1024 * 1024) return default;
                    message.Write(bytes, 0, frame.Count);
                    if (frame.EndOfMessage) return JsonSerializer.Deserialize<JsonElement>(message.GetBuffer().AsSpan(0, (int)message.Length));
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is WebSocketException or IOException or JsonException or OperationCanceledException) { return default; }
        }
    }

    private sealed class Feed(AgentResponses wire, string key, string sessionId, string? turn, long after)
    {
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);
        private readonly HashSet<string> completed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (int Index, bool Reasoning, StringBuilder Text)> open = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (int Index, string Name, JsonElement Input)> tools = new(StringComparer.Ordinal);
        private readonly string? expectedTurn = turn;
        private readonly long startSequence = after;
        private int next;
        internal readonly List<JsonElement> Records = [];
        internal string? Turn { get; private set; } = turn;
        internal long Sequence { get; private set; } = after;
        internal string? Error { get; private set; }
        internal bool Terminal { get; private set; }
        internal bool Cancelled { get; private set; }
        internal JsonElement Session { get; set; }

        internal IEnumerable<ResponseStreamPart> Frame(JsonElement frame)
        {
            switch (String(frame, "type") ?? String(frame, "kind"))
            {
                case "snapshot":
                case "records_append":
                    foreach (var record in Array(Property(frame, "records")))
                        foreach (var part in Record(record)) yield return part;
                    if (Property(frame, "session") is { ValueKind: JsonValueKind.Object } snapshot) ApplySession(snapshot);
                    break;
                case "session": ApplySession(ObjectOr(frame, "session")); break;
                case "done": Terminal = true; break;
                case "error": Error = String(frame, "message") ?? String(frame, "error") ?? "Ellipsis stream failed."; Terminal = true; break;
                case "delta":
                    var delta = ObjectOr(frame, "delta");
                    var deltaTurn = String(delta, "turn_id");
                    if (Turn is not null && deltaTurn is not null && Turn != deltaTurn) break;
                    Turn ??= deltaTurn;
                    if (String(Safe(delta, key), "text") is { Length: > 0 } text)
                        foreach (var part in Append(String(delta, "kind") == "reasoning", text)) yield return part;
                    break;
            }
        }

        internal void ApplySession(JsonElement session)
        {
            Session = session;
            var lifecycle = Property(session, "lifecycle");
            switch (String(lifecycle, "status") ?? String(session, "status"))
            {
                case "error": case "failed": Error ??= String(lifecycle, "detail") ?? String(session, "error") ?? "Ellipsis session failed."; Terminal = true; break;
                case "stopped": case "cancelled": Cancelled = true; Terminal = true; break;
                case "completed": case "closed": case "idle": Terminal = true; break;
            }
        }

        internal void Skip(IEnumerable<JsonElement> records)
        {
            foreach (var record in records) seen.Add(RecordId(record));
        }

        private static string RecordId(JsonElement record)
            => String(record, "id") ?? (Long(record, "feed_seq") is { } n ? $"feed-{n}" : record.GetRawText());

        internal IEnumerable<ResponseStreamPart> Record(JsonElement record)
        {
            var seq = Long(record, "feed_seq");
            if (seq <= startSequence) yield break;
            var id = RecordId(record);
            if (!seen.Add(id)) yield break;
            Sequence = Math.Max(Sequence, seq ?? 0);
            var row = Safe(record, key);
            var rowTurn = String(record, "turn_id");
            if (expectedTurn is not null && rowTurn is not null && rowTurn != expectedTurn) yield break;
            if (rowTurn is not null) Turn = rowTurn;
            Records.Add(row);
            var payload = ObjectOr(row, "payload");
            var kind = String(row, "kind") ?? String(row, "source");
            var type = String(row, "record_type");
            if (kind is "claude_code" or "claude_sdk" or "claude")
            {
                type = String(payload, "type") ?? type;
                var parts = Array(Property(ObjectOr(payload, "message"), "content"));
                if (type is "assistant" or "user")
                {
                    foreach (var part in parts)
                    {
                        var nativeId = String(part, "id");
                        switch (String(part, "type"))
                        {
                            case "text" when type == "assistant":
                                foreach (var update in Content(false, String(part, "text"), nativeId)) yield return update;
                                break;
                            case "thinking":
                                foreach (var update in Content(true, String(part, "thinking") ?? String(part, "text"), nativeId)) yield return update;
                                break;
                            case "tool_use":
                                if (nativeId is not null && tools.ContainsKey(nativeId)) break;
                                var name = String(part, "name") ?? "claude_tool";
                                var input = Property(part, "input") is { ValueKind: not JsonValueKind.Undefined } value ? value : part;
                                var index = wire.NextIndex;
                                var toolId = nativeId ?? $"{Id}-tool-{++next}";
                                tools[toolId] = (index, name, input);
                                yield return wire.StartTool(new ResponseMcpCallItem { Id = toolId, Name = name, ServerLabel = Id, Status = "in_progress", Arguments = input.GetRawText() });
                                break;
                            case "tool_result":
                                var call = String(part, "tool_use_id") ?? $"{Id}-tool-{++next}";
                                var failed = Property(part, "is_error").ValueKind == JsonValueKind.True;
                                var result = Property(part, "content") is { ValueKind: not JsonValueKind.Undefined } content ? content : part;
                                if (tools.Remove(call, out var pending))
                                    yield return wire.EndTool(pending.Index, AgentWireMetadata.Activity(Id, call, pending.Name, result, pending.Input, failed));
                                else foreach (var update in wire.Tool(AgentWireMetadata.Activity(Id, call, "claude_tool", result, failed: failed))) yield return update;
                                break;
                        }
                    }
                }
                else if (type == "result")
                {
                    var text = String(payload, "result");
                    if (Property(payload, "is_error").ValueKind == JsonValueKind.True) Error ??= text ?? "Ellipsis Claude Code execution failed.";
                    else foreach (var update in Content(false, text, id)) yield return update;
                }
                yield break;
            }
            if (kind is "codex" or "codex_app_server" || String(row, "source") == "codex")
            {
                var method = String(payload, "method") ?? type;
                var args = ObjectOr(payload, "params");
                if (method is "item/completed" or "item.completed")
                {
                    var item = ObjectOr(args, "item");
                    var name = String(item, "type") ?? "codex_tool";
                    var itemId = String(item, "id");
                    if (name is "agentMessage" or "agent_message" or "reasoning" or "plan")
                        foreach (var part in Content(name is "reasoning" or "plan", CodexText(item), itemId)) yield return part;
                    else foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"{Id}-tool-{++next}", ToolName(name), item, item,
                        String(item, "status") == "failed"))) yield return part;
                }
                if (method is "turn/failed" or "turn.failed") Error ??= String(args, "error") ?? "Ellipsis Codex turn failed.";
                yield break;
            }
            if (type is "turn_started") Turn = String(payload, "turn_id") ?? Turn;
            if (type is "turn_failed" or "execution_failed") Error ??= String(payload, "error") ?? String(payload, "message") ?? "Ellipsis turn failed.";
            if (type is not null)
                foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"{Id}-record-{++next}", ToolName(type), row))) yield return part;
        }

        private IEnumerable<ResponseStreamPart> Append(bool reasoning, string text)
        {
            var slot = (Turn ?? sessionId) + (reasoning ? "-reasoning" : "-text");
            if (!open.TryGetValue(slot, out var item))
            {
                item = (wire.NextIndex, reasoning, new StringBuilder());
                open[slot] = item;
                if (reasoning) yield return wire.StartReasoning(slot);
                else foreach (var part in wire.StartText(slot)) yield return part;
            }
            item.Text.Append(text);
            yield return reasoning ? wire.ReasoningDelta(item.Index, text, slot) : wire.TextDelta(item.Index, text, slot);
        }

        private IEnumerable<ResponseStreamPart> Content(bool reasoning, string? text, string? id)
        {
            if (string.IsNullOrEmpty(text) || !completed.Add($"{Turn}:{reasoning}:{id ?? text}")) yield break;
            if (!reasoning && completed.Contains($"{Turn}:False:content:{text}")) yield break;
            completed.Add($"{Turn}:{reasoning}:content:{text}");
            var slot = (Turn ?? sessionId) + (reasoning ? "-reasoning" : "-text");
            if (open.Remove(slot, out var pending))
            {
                var current = pending.Text.ToString();
                if (text.StartsWith(current, StringComparison.Ordinal) && text.Length > current.Length)
                    yield return reasoning ? wire.ReasoningDelta(pending.Index, text[current.Length..], slot)
                        : wire.TextDelta(pending.Index, text[current.Length..], slot);
                else if (!text.StartsWith(current, StringComparison.Ordinal)) text = current;
                foreach (var part in End(pending.Index, reasoning, text, slot)) yield return part;
            }
            else if (!reasoning)
                foreach (var part in wire.Text(text)) yield return part;
            else
            {
                var itemId = $"{Id}-reasoning-{++next}";
                var index = wire.NextIndex;
                yield return wire.StartReasoning(itemId);
                yield return wire.ReasoningDelta(index, text, itemId);
                foreach (var part in wire.EndReasoning(index, text, itemId)) yield return part;
            }
        }

        internal IEnumerable<ResponseStreamPart> Close()
        {
            foreach (var (id, item) in open)
                foreach (var part in End(item.Index, item.Reasoning, item.Text.ToString(), id)) yield return part;
            foreach (var (id, pending) in tools)
                yield return wire.EndTool(pending.Index, AgentWireMetadata.Activity(Id, id, pending.Name,
                    Element(new { status = "result_unavailable" }), pending.Input));
        }

        private IEnumerable<ResponseStreamPart> End(int index, bool reasoning, string text, string id)
            => reasoning ? wire.EndReasoning(index, text, id) : wire.EndText(index, text, itemId: id);

        private static string? CodexText(JsonElement item)
        {
            foreach (var field in new[] { "text", "content", "message", "summary" })
            {
                if (String(item, field) is { } text) return text;
                var lines = Array(Property(item, field)).Select(value => value.ValueKind == JsonValueKind.String ? value.GetString() : String(value, "text"));
                var joined = string.Join('\n', lines.Where(line => !string.IsNullOrWhiteSpace(line)));
                if (joined.Length > 0) return joined;
            }
            return null;
        }

        private static string ToolName(string name) => "ellipsis_" + string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_'));
    }
}
