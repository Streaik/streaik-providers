using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.BaguetteBot;

internal sealed partial class BaguetteBotProvider
{
    private sealed record Frame(string Type, JsonElement? Data);
    private sealed record MessageText(int Index, string ItemId, StringBuilder Text);

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var plan = BuildPlan(request, stream: true);
        using var deadline = Deadline(plan, ct);
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var writer = new AgentResponses(request.Model!, Id);
        if (plan.Operation != "messages")
        {
            var operation = await ExecuteOperationAsync(client, key, plan, deadline.Token);
            yield return writer.Created();
            foreach (var activity in Activities(plan, operation.Raw))
                foreach (var part in writer.Tool(activity)) yield return part;
            yield return writer.Finished(operation.Metadata);
            yield break;
        }

        var token = deadline.Token;
        await PrepareAsync(client, key, plan, token);
        // Subscribe before dispatch: fast runs may finish before POST returns.
        using var eventsRequest = Request(key, HttpMethod.Get, plan.Path + "/events");
        eventsRequest.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await NativeHttp.SendAsync(client, eventsRequest, token);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Expected BaguetteBot event stream.");
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(stream);
        await using var frames = Frames(reader, token).GetAsyncEnumerator(token);
        while (await frames.MoveNextAsync() && frames.Current.Type != "ready") { }
        if (frames.Current is not { Type: "ready", Data: { } ready } || Required(ready, "agent_id") != plan.Agent)
            throw new IOException("BaguetteBot stream did not become ready for the selected agent; no task was submitted.");

        var run = await DispatchAsync(client, key, plan, token);
        var received = new List<Frame> { new("ready", Safe(ready)), new("run", run) };
        var omitted = 0;
        var eventSize = ready.GetRawText().Length + run.GetRawText().Length;
        var texts = new Dictionary<string, MessageText>(StringComparer.Ordinal);
        JsonElement? completed = String(run, "status") == "working" ? null : run;
        yield return writer.Created();
        yield return writer.InProgress(NativeMetadata(plan, run, [], events: received.ToArray()));

        while (!completed.HasValue && await frames.MoveNextAsync())
        {
            var frame = frames.Current;
            if (frame.Data is { } data)
            {
                var raw = Safe(data);
                var size = raw.GetRawText().Length;
                if (received.Count < 256 && size <= 2 * 1024 * 1024 - eventSize)
                {
                    received.Add(new(frame.Type, raw));
                    eventSize += size;
                }
                else omitted++;

                if (frame.Type == "delta" && String(raw, "text") is { Length: > 0 } delta)
                    foreach (var part in Append(Required(raw, "message_id"), delta)) yield return part;
                else
                {
                    yield return writer.InProgress(NativeMetadata(plan, run, [], events: new[] { new Frame(frame.Type, raw) }));
                    if (frame.Type is "message" or "message.updated" && String(raw, "role") == "assistant" && String(raw, "content") is { } text)
                        foreach (var part in Snapshot(Required(raw, "id"), text)) yield return part;
                }
            }
            if (frame.Type == ":comment" || frame.Type == "status" && String(frame.Data ?? default, "status") is "idle" or "blocked")
                completed = await TryCompleteAsync(client, key, plan, run, token);
        }

        completed ??= await TryCompleteAsync(client, key, plan, run, token);
        if (completed is not { } final) throw new IOException("BaguetteBot events closed while the agent was still working. The remote task was not stopped.");
        foreach (var message in Messages(final))
            if (String(message, "role") == "assistant" && String(message, "content") is { } text)
                foreach (var part in Snapshot(Required(message, "id"), text)) yield return part;
        if (texts.Count == 0 && String(final, "output") is { Length: > 0 } output)
            foreach (var part in Append("output-" + Required(run, "message_id"), output)) yield return part;
        foreach (var message in texts.Values)
            foreach (var part in writer.EndText(message.Index, message.Text.ToString(), itemId: message.ItemId)) yield return part;
        foreach (var activity in Activities(plan, final))
            foreach (var part in writer.Tool(activity)) yield return part;

        var turn = await CompleteAsync(client, key, plan, final, new { frames = received, omitted }, token);
        yield return turn.Status == "failed" ? writer.Failed(Result(writer, turn)) : writer.Finished(turn.Metadata);

        JsonElement Safe(JsonElement raw) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(raw), key);

        IEnumerable<ResponseStreamPart> Append(string id, string delta)
        {
            if (!texts.TryGetValue(id, out var text))
            {
                text = new(writer.NextIndex, "msg_" + Guid.NewGuid().ToString("N"), new());
                texts.Add(id, text);
                foreach (var part in writer.StartText(text.ItemId)) yield return part;
            }
            text.Text.Append(delta);
            yield return writer.TextDelta(text.Index, delta, text.ItemId);
        }

        IEnumerable<ResponseStreamPart> Snapshot(string id, string text)
        {
            var current = texts.TryGetValue(id, out var existing) ? existing.Text.ToString() : "";
            // Revisions are retained in the native event; only new suffixes can be streamed as text deltas.
            return text.Length > current.Length && text.StartsWith(current, StringComparison.Ordinal) ? Append(id, text[current.Length..]) : [];
        }
    }

    private static async IAsyncEnumerable<Frame> Frames(StreamReader reader, [EnumeratorCancellation] CancellationToken ct)
    {
        var type = "message";
        var payload = new StringBuilder();
        var comment = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (payload.Length > 0) yield return new(type, JsonSerializer.Deserialize<JsonElement>(payload.ToString(), Json));
                else if (comment) yield return new(":comment", null);
                payload.Clear();
                type = "message";
                comment = false;
                continue;
            }
            if (line.StartsWith(':')) { comment = true; continue; }
            if (line.StartsWith("event:", StringComparison.Ordinal)) type = line[6..].TrimStart(' ');
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (payload.Length + (long)line.Length > 2 * 1024 * 1024) throw new JsonException("BaguetteBot event exceeds 2 MiB.");
                payload.Append(line.AsSpan(5).TrimStart(' ')).Append('\n');
            }
        }
    }
}
