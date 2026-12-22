using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Tavily;

internal sealed partial class TavilyProvider
{
    private static async IAsyncEnumerable<ResponseStreamPart> StreamResearchAsync(HttpClient client, Call call, [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = Post(call.Path, call.Options, Bearer(call.Key), EmptyHeaders, Json, "text/event-stream");
        using var response = await SendAsync(client, request, ct);
        AgentResponses? writer = null;
        var sources = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var activities = new Dictionary<string, (int Index, ResponseMcpCallItem Item)>(StringComparer.Ordinal);
        var closedActivities = new HashSet<string>(StringComparer.Ordinal);
        var output = new StringBuilder();
        var heldText = "";
        int? textIndex = null;
        string? requestId = null, finishReason = null, failure = null;
        ResponseUsage? usage = null;
        var rawUsage = default(JsonElement);
        var last = default(JsonElement);
        var structured = default(JsonElement);
        var terminal = false;

        await foreach (var (eventName, data) in ReadNamedSseAsync(response, ct))
        {
            if (data.Trim() == "[DONE]") { terminal = true; break; }
            using var frame = JsonDocument.Parse(data);
            var raw = frame.RootElement;
            if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Tavily returned an invalid research event.");
            // Text is sanitized after joining deltas so a credential split over two chunks is never emitted.
            last = SafeResult(raw, call.Key);
            requestId = String(last, "request_id") ?? String(last, "id") ?? requestId;
            if (writer is null)
            {
                writer = new(call.Model, Id, requestId, CreatedAt(last));
                yield return writer.Created();
            }
            if (eventName == "error" || String(last, "object") == "error" || String(last, "status") == "failed")
            {
                failure = Error(last);
                break;
            }
            if (Usage(last) is { } updatedUsage)
            {
                usage = updatedUsage;
                rawUsage = Property(last, "usage");
            }
            AddSources(Property(last, "sources"));
            var hasDelta = false;
            var choices = Array(Property(raw, "choices")).ToArray();
            var safeChoices = Array(Property(last, "choices")).ToArray();
            for (var i = 0; i < choices.Length; i++)
            {
                var choice = safeChoices[i];
                finishReason = String(choice, "finish_reason") ?? finishReason;
                var delta = Property(choice, "delta");
                AddSources(Property(delta, "sources"));
                var tools = Property(delta, "tool_calls");
                foreach (var start in Array(Property(tools, "tool_call")))
                {
                    var activity = String(start, "id") ?? $"tavily_tool_{Guid.NewGuid():N}";
                    if (activities.ContainsKey(activity) || closedActivities.Contains(activity)) continue;
                    var item = new ResponseMcpCallItem { Id = activity, ServerLabel = Id, Name = String(start, "name") ?? "tavily_tool",
                        Arguments = start.GetRawText(), Status = "in_progress" };
                    activities[activity] = (writer.NextIndex, item);
                    yield return writer.StartTool(item);
                }
                foreach (var end in Array(Property(tools, "tool_response")))
                {
                    AddSources(Property(end, "sources"));
                    var activity = String(end, "id") ?? $"tavily_tool_{Guid.NewGuid():N}";
                    if (!closedActivities.Add(activity)) continue;
                    if (!activities.Remove(activity, out var pending))
                    {
                        var start = new ResponseMcpCallItem { Id = activity, ServerLabel = Id, Name = String(end, "name") ?? "tavily_tool",
                            Arguments = "{}", Status = "in_progress" };
                        pending = (writer.NextIndex, start);
                        yield return writer.StartTool(start);
                    }
                    pending.Item.Output = end;
                    pending.Item.Status = "completed";
                    yield return writer.EndTool(pending.Index, pending.Item);
                }

                var content = Property(Property(choices[i], "delta"), "content");
                if (content.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    content = Property(delta, "content");
                    structured = content;
                }
                var text = Content(content);
                if (text.Length == 0) continue;
                hasDelta = true;
                var buffered = AgentWireMetadata.VisibleText(heldText + text, call.Key, final: true);
                var next = AgentWireMetadata.VisibleText(buffered, call.Key);
                heldText = buffered[next.Length..];
                if (next.Length == 0) continue;
                if (next.Length > 8 * 1024 * 1024 - output.Length) throw new IOException("Tavily research exceeded the output size limit.");
                output.Append(next);
                if (textIndex is null)
                {
                    textIndex = writer.NextIndex;
                    foreach (var part in writer.StartText()) yield return part;
                }
                yield return writer.TextDelta(textIndex.Value, next);
            }

            // Non-content events often carry status, tool activity or usage that has no Responses equivalent.
            if (!hasDelta) yield return writer.InProgress(new { request_id = requestId, @event = eventName, raw = last }, includeOutput: false);
            if (String(last, "status") == "completed") terminal = true;
        }

        if (writer is null) throw new IOException("Tavily returned an empty research stream.");
        if (textIndex is null && (output.Length > 0 || heldText.Length > 0 || sources.Count > 0))
        {
            textIndex = writer.NextIndex;
            foreach (var part in writer.StartText()) yield return part;
        }
        if (textIndex is { } index)
        {
            if (heldText.Length > 0) yield return writer.TextDelta(index, heldText);
            var final = output.Append(heldText).ToString();
            foreach (var part in writer.EndText(index, final, Citations(sources.Values, final.Length))) yield return part;
        }
        var metadata = new
        {
            request_id = requestId, finish_reason = finishReason, raw = last,
            sources = sources.Values.ToArray(), usage = rawUsage.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : rawUsage,
            structured_output = structured.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : structured
        };
        if (failure is not null || !terminal && finishReason is null)
            yield return writer.Failed(metadata, failure ?? "Tavily research ended without a terminal event.", usage);
        else if (finishReason is "length" or "content_filter")
        {
            var result = writer.Result("incomplete", metadata, usage);
            result.IncompleteDetails = JsonSerializer.SerializeToElement(new { reason = finishReason == "length" ? "max_output_tokens" : finishReason });
            yield return writer.Incomplete(result);
        }
        else yield return writer.Finished(metadata, usage);

        void AddSources(JsonElement rows)
        {
            foreach (var row in Array(rows))
                if (WebTaskInput.HttpUrl(String(row, "url")) is { } url) sources.TryAdd(url, row);
        }
    }
}
