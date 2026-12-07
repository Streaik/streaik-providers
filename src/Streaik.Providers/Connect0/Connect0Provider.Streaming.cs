using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class Connect0Provider
{
    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (route, options) = Prepare(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var deadline = Deadline(options, ct, out var until);
        var turn = await ExecuteAsync(client, key, route, request, options, deadline.Token);
        var wire = new AgentResponses(route.Model, Id);
        yield return wire.Created();
        var receipt = Receipt(turn);
        var index = wire.NextIndex;
        yield return wire.StartTool(new ResponseMcpCallItem { Id = receipt.Id, Name = receipt.Name,
            Arguments = receipt.Arguments, ServerLabel = Id, Status = "in_progress" });

        if ((route.Operation is "create_run" or "replay_run" or "stream_run") && !Terminal(turn.Reply.Raw))
        {
            var agentId = String(turn.Reply.Raw, "agent_id") is { } id ? Segment(id, "agent ID")
                : await AgentIdAsync(client, key, route, deadline.Token);
            var path = $"{route.AgentsPath}/{Escape(agentId)}/runs/{Escape(turn.Run!)}/stream";
            await foreach (var frame in RunEventsAsync(client, path, key, deadline.Token))
                yield return wire.InProgress(new { account_slug = route.Account, agent_slug = route.Agent, run_id = turn.Run,
                    thread_id = turn.Thread, events = new[] { frame } });

            // The event stream has no stable token schema. Fetch the authoritative output/status.
            var terminal = await SendAsync(client, key, HttpMethod.Get, route.RunPath(turn.Run!), null, deadline.Token);
            turn = turn with { Reply = terminal, Thread = String(terminal.Raw, "thread_id") ?? turn.Thread };
            turn = await WaitAsync(client, key, turn, until, ct);
        }

        var finalReceipt = Receipt(turn);
        finalReceipt.Id = receipt.Id;
        yield return wire.EndTool(index, finalReceipt);
        if (Text(turn) is { Length: > 0 } text)
        {
            index = wire.NextIndex;
            foreach (var part in wire.StartText()) yield return part;
            yield return wire.TextDelta(index, text);
            foreach (var part in wire.EndText(index, text)) yield return part;
        }
        var metadata = Metadata(turn);
        yield return Status(turn) switch
        {
            "completed" => wire.Finished(metadata),
            "failed" => wire.Failed(wire.Result("failed", metadata)),
            _ => wire.Incomplete(wire.Result("incomplete", metadata))
        };
    }

    private static async IAsyncEnumerable<JsonElement> RunEventsAsync(HttpClient client, string path, string key,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.Bearer(key)(request.Headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Expected a Connect0 event stream.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var data = new System.Text.StringBuilder();
        string? cursor = null, name = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrEmpty(line))
            {
                if (data.Length > 0)
                {
                    var payload = data.ToString();
                    if (payload.Trim() == "[DONE]") yield break;
                    yield return NativeMediaOptions.SafeResult(Element(new { event_name = name, cursor, raw = ParseJsonOrText(payload) }), key);
                }
                data.Clear(); name = null;
                if (line is null) yield break;
                continue;
            }
            var separator = line.IndexOf(':');
            if (separator == 0) continue;
            var field = separator < 0 ? line : line[..separator];
            var value = separator < 0 ? "" : line[(separator + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
            switch (field)
            {
                case "id" when !value.Contains('\0'): cursor = value; break;
                case "event": name = value; break;
                case "data":
                    if (data.Length + (long)value.Length > 1024 * 1024) throw new IOException("Connect0 event exceeds the gateway size limit.");
                    if (data.Length > 0) data.Append('\n');
                    data.Append(value);
                    break;
            }
        }
    }
}
