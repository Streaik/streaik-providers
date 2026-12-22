using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class NimblesiteProvider
{
    private sealed class TurnOutput(string model, string key)
    {
        private readonly StringBuilder text = new(), thoughts = new();
        private readonly Dictionary<string, NativeTool> tools = new(StringComparer.Ordinal);
        private readonly List<JsonElement> updates = [];
        private int? textIndex, thoughtIndex;
        private int textVisible, thoughtVisible;
        public AgentResponses Wire { get; } = new(model, Id);
        public bool Started { get; private set; }

        public IEnumerable<ResponseStreamPart> Begin()
        {
            if (Started) yield break;
            Started = true;
            yield return Wire.Created();
        }

        public IEnumerable<ResponseStreamPart> Update(JsonElement update)
        {
            var kind = String(update, "sessionUpdate");
            var content = Property(update, "content");
            if ((kind is "agent_message_chunk" or "agent_thought_chunk") && String(content, "type") == "text"
                && String(content, "text") is { Length: > 0 } chunk)
            {
                foreach (var part in Begin()) yield return part;
                if (kind == "agent_message_chunk")
                {
                    if (textIndex is null)
                    {
                        textIndex = Wire.NextIndex;
                        foreach (var part in Wire.StartText()) yield return part;
                    }
                    text.Append(chunk);
                    var visible = AgentWireMetadata.VisibleText(text.ToString(), key);
                    if (visible.Length > textVisible) yield return Wire.TextDelta(textIndex.Value, visible[textVisible..]);
                    textVisible = visible.Length;
                }
                else
                {
                    if (thoughtIndex is null)
                    {
                        thoughtIndex = Wire.NextIndex;
                        yield return Wire.StartReasoning();
                    }
                    thoughts.Append(chunk);
                    var visible = AgentWireMetadata.VisibleText(thoughts.ToString(), key);
                    if (visible.Length > thoughtVisible) yield return Wire.ReasoningDelta(thoughtIndex.Value, visible[thoughtVisible..]);
                    thoughtVisible = visible.Length;
                }
                if (Property(update, "_meta").ValueKind == JsonValueKind.Object)
                    updates.Add(Safe(Element(new { sessionUpdate = kind, _meta = Property(update, "_meta") }), key));
                yield break;
            }

            var safe = Safe(update, key);
            updates.Add(safe);
            if (kind is not ("tool_call" or "tool_call_update") || String(safe, "toolCallId") is not { Length: > 0 } id) yield break;
            var nap = Nap(safe);
            // A client tool is emitted only from the actual JSON-RPC request, not the progress notification.
            if (String(nap, "executionTarget") == "client" || kind == "tool_call_update" && !tools.ContainsKey(id)) yield break;
            if (!tools.TryGetValue(id, out var tool))
            {
                foreach (var part in Begin()) yield return part;
                var name = String(nap, "toolName") ?? String(safe, "title") ?? "nimblesite_tool";
                tool = new(Wire.NextIndex, "mcp_nimblesite_" + Guid.NewGuid().ToString("N"), name, Property(safe, "rawInput"));
                tools.Add(id, tool);
                yield return Wire.StartTool(ToolItem(tool, "in_progress", null));
            }
            if (Property(safe, "rawInput") is { ValueKind: not JsonValueKind.Undefined } input) tool.Input = input;
            if (!tool.Finished && String(safe, "status") is ("completed" or "failed"))
            {
                var status = String(safe, "status")!;
                tool.Finished = true;
                yield return Wire.EndTool(tool.Index, ToolItem(tool, status, safe));
            }
        }

        private static ResponseMcpCallItem ToolItem(NativeTool tool, string status, JsonElement? update)
        {
            var output = update is { } value && Property(value, "rawOutput") is { ValueKind: not JsonValueKind.Undefined } raw ? raw : update;
            return new() { Id = tool.Id, ServerLabel = Id, Name = tool.Name,
                Arguments = tool.Input.ValueKind == JsonValueKind.Undefined ? "{}" : tool.Input.GetRawText(),
                Status = status, Output = status == "completed" ? output : null, Error = status == "failed" ? output : null };
        }

        public IEnumerable<ResponseStreamPart> End()
        {
            if (textIndex is { } message)
            {
                var visible = AgentWireMetadata.VisibleText(text.ToString(), key, final: true);
                if (visible.Length > textVisible) yield return Wire.TextDelta(message, visible[textVisible..]);
                foreach (var part in Wire.EndText(message, visible)) yield return part;
            }
            if (thoughtIndex is { } thought)
            {
                var visible = AgentWireMetadata.VisibleText(thoughts.ToString(), key, final: true);
                if (visible.Length > thoughtVisible) yield return Wire.ReasoningDelta(thought, visible[thoughtVisible..]);
                foreach (var part in Wire.EndReasoning(thought, visible)) yield return part;
            }
            foreach (var tool in tools.Values.Where(tool => !tool.Finished))
                yield return Wire.EndTool(tool.Index, ToolItem(tool, "incomplete", null));
        }

        public object Metadata(string session, JsonElement terminal, string status) => new { sessionId = session, status, terminal, updates };

        public ResponseStreamPart Finish(string session, JsonElement terminal, string stop)
        {
            var meta = Nap(terminal);
            var input = Count(meta, "estimatedInputTokens");
            var output = Count(meta, "estimatedOutputTokens");
            var usage = input is null && output is null ? null : new ResponseUsage { InputTokens = input, OutputTokens = output,
                TotalTokens = input is not null && output is not null ? SumTokens(input, output) : null };
            var metadata = Metadata(session, terminal, stop);
            if (stop == "end_turn") return Wire.Finished(metadata, usage);
            var result = Wire.Result("incomplete", metadata, usage);
            if (stop == "max_tokens") result.IncompleteDetails = Element(new { reason = "max_output_tokens" });
            return Wire.Incomplete(result);
        }

        private sealed class NativeTool(int index, string id, string name, JsonElement input)
        {
            public int Index => index;
            public string Id => id;
            public string Name => name;
            public JsonElement Input { get; set; } = input;
            public bool Finished { get; set; }
        }
    }
}
