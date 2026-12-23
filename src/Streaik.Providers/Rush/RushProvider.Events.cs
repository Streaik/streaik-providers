using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class RushProvider
{
    private static async IAsyncEnumerable<ResponseStreamPart> StreamInitialAsync(HttpClient client, string path, string key,
        LiveTurn live, AgentResponses wire, CancellationToken caller, [EnumeratorCancellation] CancellationToken deadline)
    {
        var reconnects = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (live.Cursor is { } cursor) seen.Add(cursor);
        while (!deadline.IsCancellationRequested)
        {
            live.ReadStream = true;
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(deadline);
            connection.CancelAfter(TimeSpan.FromSeconds(35));
            var token = connection.Token;
            using var request = SseGet(path + "/events", key);
            if (live.Cursor is { } last) request.Headers.Add("Last-Event-ID", last);
            using var response = await OpenAsync();
            var progressed = false;
            var queued = false;
            if (response is not null)
            {
                await using var frames = NativeHttp.ReadSseFramesAsync(response, token, dispatchTrailingFrame: false).GetAsyncEnumerator();
                while (await ReadFrameAsync(frames, token, caller))
                {
                    var (eventName, id, data) = frames.Current;
                    var frame = JsonSerializer.Deserialize<JsonElement>(data);
                    var kind = eventName is null or "message" ? String(frame, "type") ?? eventName : eventName;
                    if (id is { Length: > 0 and <= 512 } && id.All(c => c is >= ' ' and <= '~'))
                    {
                        if (seen.Add(id)) live.Cursor = id;
                        else if (kind is not ("status" or "done")) continue;
                    }
                    if (kind == "status")
                    {
                        live.Status = Status(frame);
                        queued = live.Status == "queued";
                        if (live.Status == "input_required") yield break;
                    }
                    else if (kind == "done")
                    {
                        live.Done = frame;
                        live.Status = Status(frame);
                        yield break;
                    }
                    else if (kind == "error")
                    {
                        live.Error = frame;
                        if (String(frame, "type") is null) break;
                    }
                    else
                    {
                        progressed = true;
                        foreach (var part in live.Activity(kind, frame, wire, key)) yield return part;
                    }
                }
            }
            // A queued session closes cleanly after one status frame. Keep waiting for allocation,
            // but cap consecutive reconnects for other early closes and transient transport failures.
            if ((!queued && !progressed && ++reconnects >= 3) || Finished(live.Status)) yield break;
            if (progressed || queued) reconnects = 0;
            if (!await WaitAsync(TimeSpan.FromSeconds(1), caller, deadline)) yield break;

            async Task<HttpResponseMessage?> OpenAsync()
            {
                try { return await NativeHttp.SendAsync(client, request, token); }
                catch (HttpRequestException e) when (e.StatusCode is null && !caller.IsCancellationRequested) { return null; }
                catch (OperationCanceledException) when (!caller.IsCancellationRequested && token.IsCancellationRequested) { return null; }
            }
        }
        caller.ThrowIfCancellationRequested();
    }

    private static async Task<bool> ReadFrameAsync(IAsyncEnumerator<(string? Event, string? Id, string Data)> frames,
        CancellationToken connection, CancellationToken caller)
    {
        try { return await ReadNextAsync(frames, caller); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && connection.IsCancellationRequested) { return false; }
    }

    private sealed class LiveTurn(string? cursor, string status)
    {
        private readonly Dictionary<string, (int Index, ResponseMcpCallItem Item, JsonElement Frame)> tools = new(StringComparer.Ordinal);
        public readonly HashSet<string> Messages = new(StringComparer.Ordinal);
        public string? Cursor = cursor;
        public string Status = status;
        public bool ReadStream;
        public JsonElement Done, Error;
        public string? LastMessage, Answer;

        public IEnumerable<ResponseStreamPart> Activity(string? kind, JsonElement frame, AgentResponses wire, string key)
        {
            if (kind == "message" && String(frame, "role") == "assistant" && String(frame, "content") is { Length: > 0 } text)
            {
                var visible = Redact(text, key);
                LastMessage = visible;
                Messages.Add(visible);
                foreach (var part in wire.Text(visible)) yield return part;
            }
            else if (kind == "thinking" && String(frame, "content") is { Length: > 0 } thought)
            {
                var index = wire.NextIndex;
                var id = $"rs_{Guid.NewGuid():N}";
                var visible = Redact(thought, key);
                yield return wire.StartReasoning(id);
                yield return wire.ReasoningDelta(index, visible, id);
                foreach (var part in wire.EndReasoning(index, visible, itemId: id)) yield return part;
            }
            else if (kind == "result") Answer = ResultText(Property(frame, "result")) ?? String(frame, "content") ?? Answer;
            else if (String(frame, "call_id") is { Length: > 0 } call)
            {
                if (kind == "tool_use" && !tools.ContainsKey(call))
                {
                    var item = AgentWireMetadata.Activity(Id, $"rush-tool-{Guid.NewGuid():N}", "rush_tool", default, Safe(Property(frame, "args"), key));
                    item.Output = null;
                    item.Status = "in_progress";
                    tools.Add(call, (wire.NextIndex, item, frame));
                    yield return wire.StartTool(item);
                }
                else if (kind == "tool_result")
                {
                    var known = tools.Remove(call, out var started);
                    var failed = IsFalse(frame, "success");
                    var output = Element(new { content = new[] { new { type = "text", text = Redact(String(frame, "output") ?? "", key) } },
                        isError = failed, structuredContent = new { call_id = Redact(call, key), use = Safe(started.Frame, key), result = Safe(frame, key) } });
                    var item = AgentWireMetadata.Activity(Id, known ? started.Item.Id! : $"rush-tool-{Guid.NewGuid():N}", "rush_tool", output,
                        Safe(Property(started.Frame, "args"), key), failed);
                    if (known) yield return wire.EndTool(started.Index, item);
                    else foreach (var part in wire.Tool(item)) yield return part;
                }
            }
        }

        public IEnumerable<ResponseStreamPart> FinishTools(AgentResponses wire, string key)
        {
            foreach (var (index, item, frame) in tools.Values)
            {
                var output = Element(new { content = System.Array.Empty<object>(), structuredContent = new { use = Safe(frame, key) } });
                var completed = AgentWireMetadata.Activity(Id, item.Id!, "rush_tool", output, Safe(Property(frame, "args"), key));
                completed.Status = "incomplete";
                yield return wire.EndTool(index, completed);
            }
        }
    }

    private static IEnumerable<ResponseStreamPart> Artifacts(JsonElement session, AgentResponses wire, string key)
    {
        foreach (var file in Array(Property(session, "artifacts")))
        {
            var name = String(file, "name");
            var link = String(file, "url");
            if (name is null || link is null || link.Contains(key, StringComparison.Ordinal)
                || !Uri.TryCreate(link, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
                || !url.IsDefaultPort || url.UserInfo.Length != 0 || url.Host is not ("api.phoenix.so" or "api.prix.dev")) continue;
            var safeName = Redact(name, key);
            var mime = String(file, "mime_type") ?? "application/octet-stream";
            var output = Element(new { content = new[] { new { type = "resource_link", uri = link, name = safeName, mimeType = Redact(mime, key) } },
                structuredContent = Safe(file, key) });
            foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"rush-artifact-{Guid.NewGuid():N}", "rush_artifact", output,
                new { name = safeName }))) yield return part;
        }
    }

    private static readonly string[] UsageFields = ["input_tokens", "output_tokens", "cache_read_tokens", "cache_write_tokens", "reasoning_tokens", "total_tokens", "total_cost_usd"];

    private static Dictionary<string, JsonElement> NativeUsage(JsonElement data) => UsageFields
        .Where(field => Property(data, field).ValueKind == JsonValueKind.Number)
        .ToDictionary(field => field, field => Property(data, field), StringComparer.Ordinal);

    private static ResponseUsage? Usage(JsonElement data)
    {
        var raw = NativeUsage(data);
        if (raw.Count == 0) return null;
        int? Count(string field) => Number(data, field) is long count ? (int)Math.Min(int.MaxValue, count) : null;
        var input = Count("input_tokens");
        var read = Count("cache_read_tokens");
        var write = Count("cache_write_tokens");
        var reasoning = Count("reasoning_tokens");
        return new()
        {
            InputTokens = input is not null ? SumTokens(input, read, write) : null,
            OutputTokens = Count("output_tokens"), TotalTokens = Count("total_tokens"),
            InputTokensDetails = read is not null || write is not null ? new() { CachedTokens = read, CacheWriteTokens = write } : null,
            OutputTokensDetails = reasoning is not null ? new() { ReasoningTokens = reasoning } : null,
            Raw = Element(raw), AdditionalProperties = raw.TryGetValue("total_cost_usd", out var cost) ? new() { ["cost"] = cost } : null
        };
    }
}
