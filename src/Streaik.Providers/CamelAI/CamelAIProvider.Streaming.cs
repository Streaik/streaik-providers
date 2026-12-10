using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.CamelAI;

internal sealed partial class CamelAIProvider
{
    private sealed record Frame(string? Cursor, JsonElement Raw);

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var plan = Plan(request);
        using var deadline = Deadline(plan, ct);
        using var transport = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var writer = new AgentResponses(request.Model!, Id);
        yield return writer.Created();
        var cursor = plan.Operation == "prompt"
            ? Cursor(Property(await SendAsync(client, key, HttpMethod.Get, $"{plan.Path}/state", null, transport.Token), "cursor")) : null;
        var record = await BeginAsync(client, key, plan, headers, transport.Token);
        var id = String(record, "id") ?? throw new JsonException("CamelRun returned no request ID.");
        yield return writer.InProgress(new { requestId = id, raw = Safe(record, key) });
        var display = new Display(writer, key, plan.Agent, id);
        var channel = Channel.CreateBounded<Frame>(128);
        var watcher = String(record, "state") == "running" ? WatchAsync(client, key, plan, id, cursor, channel.Writer, transport.Token) : Task.CompletedTask;
        if (watcher == Task.CompletedTask) channel.Writer.TryComplete();
        var pending = SettleAsync(client, key, plan, record, transport.Token);
        try
        {
            while (!pending.IsCompleted)
            {
                var available = channel.Reader.WaitToReadAsync(transport.Token).AsTask();
                if (await Task.WhenAny(pending, available) == pending || !await available) break;
                while (channel.Reader.TryRead(out var frame))
                    foreach (var part in display.Map(frame)) yield return part;
            }
            record = await pending;
            // Give already-live events a short window to arrive after the independent outcome read.
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(transport.Token);
            drain.CancelAfter(TimeSpan.FromMilliseconds(250));
            while (await AvailableAsync(channel.Reader, drain.Token))
            {
                while (channel.Reader.TryRead(out var frame))
                    foreach (var part in display.Map(frame)) yield return part;
            }
            var outcome = await OutcomeAsync(client, key, plan, record, transport.Token);
            foreach (var part in display.Finish(outcome)) yield return part;
            var result = Result(writer, outcome, display.Events);
            yield return result.Status switch
            {
                "failed" => writer.Failed(result), "incomplete" => writer.Incomplete(result),
                _ => writer.Finished(Metadata(outcome, display.Events), outcome.Usage)
            };
        }
        finally
        {
            await transport.CancelAsync();
            try { await watcher; } catch (OperationCanceledException) when (transport.IsCancellationRequested) { }
            if (!pending.IsCompletedSuccessfully)
                try { await pending; } catch (Exception) when (pending.IsCanceled || pending.IsFaulted) { /* Observed by the main loop, or the client disconnected. */ }
        }
    }

    private static async Task<bool> AvailableAsync(ChannelReader<Frame> reader, CancellationToken ct)
    {
        try { return await reader.WaitToReadAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
    }

    private static async Task WatchAsync(HttpClient client, string key, TurnPlan plan, string requestId, string? cursor,
        ChannelWriter<Frame> writer, CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    using var message = new HttpRequestMessage(HttpMethod.Get, $"{plan.Path}/events?snapshot=1" + (plan.Subagents ? "&subagents=1" : ""));
                    message.Headers.Authorization = new("Bearer", key);
                    message.Headers.Accept.ParseAdd("text/event-stream");
                    if (cursor is not null) message.Headers.TryAddWithoutValidation("Last-Event-ID", cursor);
                    using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Gone) { cursor = null; continue; }
                    await NativeHttp.EnsureSuccessAsync(response, message, message.Headers, ct);
                    await using var stream = await response.Content.ReadAsStreamAsync(ct);
                    using var reader = new StreamReader(stream);
                    var data = new StringBuilder();
                    string? eventId = null;
                    while (true)
                    {
                        using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        heartbeat.CancelAfter(TimeSpan.FromSeconds(20));
                        if (await reader.ReadLineAsync(heartbeat.Token) is not { } line) break;
                        if (line.Length == 0)
                        {
                            if (data.Length == 0) { eventId = null; continue; }
                            var payload = data.ToString();
                            data.Clear();
                            if (payload == "[DONE]") return;
                            var raw = JsonSerializer.Deserialize<JsonElement>(payload);
                            var next = eventId ?? Cursor(Property(raw, "cursor"));
                            eventId = null;
                            if (next is not null && (next == cursor || long.TryParse(next, out var n) && long.TryParse(cursor, out var previous) && n <= previous)) continue;
                            cursor = next ?? cursor;
                            if (!Belongs(raw, requestId)) continue;
                            await writer.WriteAsync(new(next, raw), ct);
                            if (String(raw, "type") == "response") return;
                        }
                        else if (line.StartsWith("id:", StringComparison.Ordinal)) eventId = Cursor(Element(line[3..].Trim()));
                        else if (line.StartsWith("data:", StringComparison.Ordinal))
                        {
                            if (data.Length + line.Length > 2 * 1024 * 1024) throw new JsonException("CamelRun event is too large.");
                            if (data.Length > 0) data.Append('\n');
                            data.Append(line.AsSpan(line.Length > 5 && line[5] == ' ' ? 6 : 5));
                        }
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
                {
                    // The outcome is authoritative even when the display stream is unavailable.
                    await writer.WriteAsync(new(null, Element(new { type = "transport_warning", message = "CamelRun event stream interrupted." })), ct);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(150 * (attempt + 1)), ct);
            }
        }
        finally { writer.TryComplete(); }
    }

    private static bool Belongs(JsonElement frame, string id) => String(frame, "type") == "response" ? String(frame, "id") == id
        : String(frame, "requestId") == id;
    private static string? Cursor(JsonElement value) => value.ValueKind is JsonValueKind.String or JsonValueKind.Number
        && value.ToString() is { Length: > 0 and <= 256 } s && !s.Any(char.IsControl) ? s : null;
    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);

    private sealed class Display(AgentResponses writer, string key, string agent, string requestId)
    {
        private sealed record Item(string Id, int Index, StringBuilder Text);
        private sealed record Tool(string Id, int Index, string Name, string Arguments);
        private readonly Dictionary<string, Item> texts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Item> reasoning = new(StringComparer.Ordinal);
        private readonly HashSet<int> closed = [];
        private readonly Dictionary<string, Tool> tools = new(StringComparer.Ordinal);
        private readonly HashSet<string> files = new(StringComparer.Ordinal);
        private readonly Queue<JsonElement> events = new();
        private int eventBytes;
        private string? messageIndex;
        internal IReadOnlyList<JsonElement> Events => [.. events];

        internal IEnumerable<ResponseStreamPart> Map(Frame frame)
        {
            var raw = Safe(frame.Raw, key);
            var metadata = Element(new { agentId = agent, requestId, frame.Cursor, raw });
            var length = metadata.GetRawText().Length;
            if (length <= 512 * 1024)
            {
                while (events.Count >= 256 || eventBytes + length > 512 * 1024) eventBytes -= events.Dequeue().GetRawText().Length;
                events.Enqueue(metadata);
                eventBytes += length;
            }
            yield return writer.InProgress(new { @event = metadata });
            var item = Property(raw, "event");
            var type = String(item, "type");
            if (type == "message_start") messageIndex = Cursor(Property(item, "index"));
            if (type == "message_update")
            {
                var update = Property(item, "assistantMessageEvent");
                var kind = String(update, "type");
                var index = Cursor(Property(item, "index")) ?? messageIndex ?? "0";
                var partIndex = Cursor(Property(update, "contentIndex")) ?? "0";
                var slot = $"{index}:{partIndex}";
                if (kind == "text_delta" && String(update, "delta") is { Length: > 0 } text)
                {
                    if (!texts.TryGetValue(slot, out var turn))
                    {
                        texts[slot] = turn = new($"msg_{Guid.NewGuid():N}", writer.NextIndex, new());
                        foreach (var part in writer.StartText(turn.Id)) yield return part;
                    }
                    if (closed.Contains(turn.Index)) yield break;
                    turn.Text.Append(text);
                    yield return writer.TextDelta(turn.Index, text, turn.Id);
                }
                else if (kind == "thinking_delta" && String(update, "delta") is { Length: > 0 } thought)
                {
                    if (!reasoning.TryGetValue(slot, out var turn))
                    {
                        reasoning[slot] = turn = new($"rs_{Guid.NewGuid():N}", writer.NextIndex, new());
                        yield return writer.StartReasoning(turn.Id);
                    }
                    if (closed.Contains(turn.Index)) yield break;
                    turn.Text.Append(thought);
                    yield return writer.ReasoningDelta(turn.Index, thought, turn.Id);
                }
                else if (kind == "text_end" && texts.TryGetValue(slot, out var textItem) && closed.Add(textItem.Index))
                    foreach (var part in writer.EndText(textItem.Index, textItem.Text.ToString(), itemId: textItem.Id)) yield return part;
                else if (kind == "thinking_end" && reasoning.TryGetValue(slot, out var thoughtItem) && closed.Add(thoughtItem.Index))
                    foreach (var part in writer.EndReasoning(thoughtItem.Index, thoughtItem.Text.ToString(), thoughtItem.Id)) yield return part;
            }
            else if (type == "tool_execution_start" && String(item, "toolCallId") is { Length: > 0 } handle
                && String(item, "toolName") is { Length: > 0 } name && !tools.ContainsKey(handle))
            {
                var input = Property(item, "args");
                var tool = new Tool($"camel_tool_{Guid.NewGuid():N}", writer.NextIndex, name, input.ValueKind == JsonValueKind.Object ? input.GetRawText() : "{}");
                tools.Add(handle, tool);
                yield return writer.StartTool(new() { Id = tool.Id, ServerLabel = Id, Name = tool.Name, Arguments = tool.Arguments, Status = "in_progress" });
            }
            else if (type == "tool_execution_end" && String(item, "toolCallId") is { Length: > 0 } ended && tools.Remove(ended, out var tool))
            {
                var output = Property(item, "result");
                var failed = Property(item, "isError").ValueKind == JsonValueKind.True;
                yield return writer.EndTool(tool.Index, new() { Id = tool.Id, Name = tool.Name, Arguments = tool.Arguments, ServerLabel = Id,
                    Status = failed ? "failed" : "completed", Error = failed ? Element(output.ToString()) : null,
                    Output = failed ? null : output.ValueKind == JsonValueKind.Undefined ? Element<object?>(null) : output,
                    AdditionalProperties = new() { [Id] = metadata } });
            }
            else if (type == "file_presented" && String(item, "url") is { Length: > 0 } url && files.Add(url))
                foreach (var part in writer.Tool(FileItem(item, key))) yield return part;
        }

        internal IEnumerable<ResponseStreamPart> Finish(Outcome outcome)
        {
            var result = Property(Property(outcome.Raw, "outcome"), "result");
            var finalIndex = Cursor(Property(result, "replyIndex"));
            var displayed = string.Concat(texts.Where(pair => finalIndex is null || pair.Key.StartsWith(finalIndex + ":", StringComparison.Ordinal)).Select(pair => pair.Value.Text));
            foreach (var item in texts.Values)
                if (closed.Add(item.Index))
                    foreach (var part in writer.EndText(item.Index, item.Text.ToString(), itemId: item.Id)) yield return part;
            foreach (var item in reasoning.Values)
                if (closed.Add(item.Index))
                    foreach (var part in writer.EndReasoning(item.Index, item.Text.ToString(), item.Id)) yield return part;
            foreach (var tool in tools.Values)
                yield return writer.EndTool(tool.Index, new() { Id = tool.Id, Name = tool.Name, Arguments = tool.Arguments, ServerLabel = Id,
                    Status = "incomplete" });
            if (outcome.Text is { Length: > 0 } text && text.StartsWith(displayed, StringComparison.Ordinal) && text.Length > displayed.Length)
                foreach (var part in writer.Text(text[displayed.Length..])) yield return part;
            foreach (var file in outcome.Files)
                if (String(file, "url") is { Length: > 0 } url && files.Add(url))
                    foreach (var part in writer.Tool(FileItem(file, key))) yield return part;
        }
    }
}
