using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GoogleGeminiProvider
{
    internal const string InteractionReplayKey = "googleInteractionsReplay";

    private sealed class InteractionChatSteps
    {
        private readonly SortedDictionary<int, JsonObject> steps = [];
        private readonly Dictionary<int, StringBuilder> arguments = [];
        private readonly Dictionary<int, StringBuilder> text = [];
        private readonly Dictionary<int, JsonArray> summaries = [];
        private readonly Dictionary<int, JsonArray> images = [];
        private readonly Dictionary<(int Index, string Type), List<JsonElement>> mediaChunks = [];
        private long mediaChars;

        public void Observe(JsonElement item, string? type)
        {
            if (Property(item, "index") is not { ValueKind: JsonValueKind.Number } slot || !slot.TryGetInt32(out var index)) return;
            if ((type is "step.start" or "step.stop") && Property(item, "step") is { ValueKind: JsonValueKind.Object } step)
            {
                if (!steps.TryGetValue(index, out var current)) steps[index] = (JsonObject)Copy(step)!;
                else foreach (var field in step.EnumerateObject()) current[field.Name] = Copy(field.Value);
            }
            if (type != "step.delta") return;
            var delta = Property(item, "delta");
            switch (String(delta, "type"))
            {
                case "function_call" or "tool_search_call" or "mcp_server_tool_call" or "arguments_delta" when steps.TryGetValue(index, out var call):
                    if (String(delta, "signature") is { Length: > 0 } signature) call["signature"] = signature;
                    var args = Property(delta, "arguments");
                    if (args.ValueKind == JsonValueKind.Object) call["arguments"] = Copy(args);
                    if (args.ValueKind == JsonValueKind.String) Buffer(arguments, index).Append(args.GetString());
                    break;
                case "tool_search_result" or "mcp_server_tool_result" when steps.TryGetValue(index, out var result):
                    if (String(delta, "signature") is { Length: > 0 } resultSignature) result["signature"] = resultSignature;
                    if (Property(delta, "result") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } payload)
                        result["result"] = Copy(payload);
                    break;
                case "thought_signature" when String(delta, "signature") is { Length: > 0 } thoughtSignature:
                    Step(index, "thought")["signature"] = thoughtSignature;
                    break;
                case "thought_summary" when Property(delta, "content") is { ValueKind: JsonValueKind.Object } content:
                    Step(index, "thought");
                    if (!summaries.TryGetValue(index, out var summary)) summaries[index] = summary = [];
                    summary.Add(Copy(content));
                    break;
                case "text" when String(delta, "text") is { Length: > 0 } chunk:
                    Step(index, "model_output");
                    Buffer(text, index).Append(chunk);
                    break;
                case "image":
                    Step(index, "model_output");
                    if (!images.TryGetValue(index, out var media)) images[index] = media = [];
                    media.Add(Copy(delta));
                    break;
                case "audio" or "video" when String(delta, "data") is { Length: > 0 } data:
                    mediaChars += data.Length;
                    if (mediaChars > InlineLimit * 4L / 3 + 8) throw InvalidChatMedia();
                    Step(index, "model_output");
                    var key = (index, String(delta, "type")!);
                    if (!mediaChunks.TryGetValue(key, out var fragments)) mediaChunks[key] = fragments = [];
                    fragments.Add(delta);
                    break;
            }
        }

        public JsonElement[] Complete(JsonElement result)
        {
            var terminal = Array(Property(result, "steps")).ToArray();
            var positions = terminal.Select((step, index) => (Key: Key(step), Index: index)).GroupBy(entry => entry.Key)
                .ToDictionary(group => group.Key, group => new Queue<int>(group.Select(entry => entry.Index)));
            var matched = new Dictionary<int, int>();
            var observed = steps.ToArray();
            var projected = new JsonElement[observed.Length];
            for (var i = 0; i < observed.Length; i++)
            {
                var (index, step) = observed[i];
                var canonical = default(JsonElement);
                var key = Key(JsonSerializer.SerializeToElement(step, Json));
                if (positions.TryGetValue(key, out var candidates) && candidates.TryDequeue(out var position))
                {
                    canonical = terminal[position];
                    matched.Add(position, i);
                    foreach (var field in canonical.EnumerateObject())
                        if (field.Value.ValueKind != JsonValueKind.Null)
                        {
                            if (field.NameEquals("content") && step["content"] is JsonArray prior && Copy(field.Value) is JsonArray final)
                                step["content"] = MergeContent(final, prior);
                            else step[field.Name] = Copy(field.Value);
                        }
                }
                // Deltas are the full arguments, not a suffix of the JSON at step.start.
                // Use a non-empty final object when present, otherwise rebuild from the deltas.
                var finalArgs = Property(canonical, "arguments");
                if (arguments.TryGetValue(index, out var args) && args.Length > 0
                    && (finalArgs.ValueKind != JsonValueKind.Object || !finalArgs.EnumerateObject().Any()))
                    step["arguments"] = ParseArguments(args.ToString());
                if (summaries.TryGetValue(index, out var summary) && step["summary"] is not JsonArray { Count: > 0 }) step["summary"] = summary;
                var output = step["content"] as JsonArray;
                if (text.TryGetValue(index, out var content) && (output is null || !output.Any(part => HasContent(part, "text"))))
                {
                    output ??= [];
                    output.Insert(0, TextPart(content.ToString()));
                }
                if (images.TryGetValue(index, out var media)) output = MergeContent(output ?? [], media);
                foreach (var type in new[] { "audio", "video" })
                {
                    if (!mediaChunks.TryGetValue((index, type), out var fragments)
                        || output?.Any(part => HasInlineContent(part, type)) == true) continue;
                    output ??= [];
                    // A URI-only snapshot cannot replace the inline bytes requested by chat.
                    for (var partIndex = output.Count - 1; partIndex >= 0; partIndex--)
                        if (HasContent(output[partIndex], type)) output.RemoveAt(partIndex);
                    output.Add(JoinChatMedia(type, fragments));
                }
                if (output is not null && output.Parent is null) step["content"] = output;
                projected[i] = JsonSerializer.SerializeToElement(step, Json);
            }

            if (matched.Count == observed.Length)
                return terminal.Select((step, index) => matched.TryGetValue(index, out var i) ? projected[i] : step).ToArray();
            // A sparse completion must not discard already assembled steps. Insert any terminal-only
            // steps before their next known neighbor, leaving other streamed steps in index order.
            var merged = projected.ToList();
            for (var i = 0; i < terminal.Length; i++)
            {
                if (matched.ContainsKey(i)) continue;
                var next = i + 1;
                while (next < terminal.Length && !matched.ContainsKey(next)) next++;
                if (next < terminal.Length) merged.Insert(merged.IndexOf(projected[matched[next]]), terminal[i]);
                else merged.Add(terminal[i]);
            }
            return merged.ToArray();

            static (string? Type, string? CallId) Key(JsonElement step) => (String(step, "type"), String(step, "id") ?? String(step, "call_id"));
        }

        private JsonObject Step(int index, string type)
            => steps.TryGetValue(index, out var step) ? step : steps[index] = new JsonObject { ["type"] = type };

        private static StringBuilder Buffer(Dictionary<int, StringBuilder> buffers, int index)
            => buffers.TryGetValue(index, out var buffer) ? buffer : buffers[index] = new();

        // Snapshots may repeat a modality or omit it entirely. Prefer the richer snapshot for a
        // modality that it actually carries, otherwise retain the assembled deltas for that step.
        private static JsonArray MergeContent(JsonArray preferred, JsonArray fallback)
        {
            foreach (var type in new[] { "text", "image", "audio", "video" })
                if (!preferred.Any(part => HasContent(part, type)))
                    foreach (var part in fallback.Where(part => HasContent(part, type))) preferred.Add(part!.DeepClone());
            return preferred;
        }

        private static bool HasContent(JsonNode? part, string type) => part is JsonObject obj && (string?)obj["type"] == type
            && (type == "text" ? (string?)obj["text"] is { Length: > 0 }
                : (string?)obj["data"] is { Length: > 0 } || (string?)obj["uri"] is { Length: > 0 });

        private static bool HasInlineContent(JsonNode? part, string type) => part is JsonObject obj
            && (string?)obj["type"] == type && (string?)obj["data"] is { Length: > 0 };
    }

    private static Dictionary<string, JsonElement>? CaptureInteractionReplay(string model, JsonElement[] steps)
    {
        // The generated bytes are delivered separately. Do not duplicate them in reasoning metadata
        // or replay a partial signed turn without its media. Explicit media input is independent.
        if (steps.Any(step => String(step, "type") == "model_output"
            && Array(Property(step, "content")).Any(part => String(part, "type") is "image" or "audio" or "video"))) return null;
        var replay = steps.Where(step => String(step, "type") is "thought" or "model_output" or "function_call"
            || IsInternalToolStep(String(step, "type"))).ToArray();
        if (!replay.Any(step => String(step, "type") == "thought" || IsInternalToolStep(String(step, "type")))
            && !replay.Skip(1).Any(step => String(step, "type") == "model_output"))
            return null;
        return new() { [InteractionReplayKey] = JsonSerializer.SerializeToElement(new { model, steps = replay }, Json) };
    }

    private static bool IsInternalToolStep(string? type) => type is "tool_search_call" or "tool_search_result"
        or "mcp_server_tool_call" or "mcp_server_tool_result";

    // A returned snapshot supplies native thought steps and boundaries, never extra client calls or results.
    // The original UI message and its checked approvals still own the text and function call arguments.
    private static List<JsonNode>? TryReplayInteractionRound(JsonElement snapshot, string model, JsonArray output, List<JsonObject> calls)
    {
        if (String(snapshot, "model") != model || Property(snapshot, "steps") is not { ValueKind: JsonValueKind.Array } steps
            || output.Any(part => (string?)part?["type"] != "text")) return null;
        var replay = new List<JsonNode>();
        var text = new StringBuilder();
        var callIndex = 0;
        var internalCalls = new HashSet<(string Type, string Id)>();
        foreach (var step in Array(steps))
        {
            switch (String(step, "type"))
            {
                case "thought":
                    replay.Add(Copy(step)!);
                    break;
                case "tool_search_call" or "mcp_server_tool_call":
                    if (String(step, "id") is not { Length: > 0 } id || String(step, "signature") is not { Length: > 0 }
                        || !internalCalls.Add((String(step, "type")!, id))) return null;
                    replay.Add(Copy(step)!);
                    break;
                case "tool_search_result" or "mcp_server_tool_result":
                    var callType = String(step, "type") == "tool_search_result" ? "tool_search_call" : "mcp_server_tool_call";
                    if (String(step, "call_id") is not { Length: > 0 } callId || String(step, "signature") is not { Length: > 0 }
                        || !internalCalls.Remove((callType, callId))) return null;
                    replay.Add(Copy(step)!);
                    break;
                case "model_output" when Property(step, "content") is { ValueKind: JsonValueKind.Array } content:
                    foreach (var part in Array(content))
                    {
                        if (String(part, "type") != "text" || String(part, "text") is not { } value) return null;
                        text.Append(value);
                    }
                    replay.Add(Copy(step)!);
                    break;
                case "function_call" when callIndex < calls.Count:
                    var call = calls[callIndex++];
                    if (String(step, "id") != (string?)call["id"] || String(step, "name") != (string?)call["name"]
                        || String(step, "signature") != (string?)call["signature"]
                        || !JsonNode.DeepEquals(call["arguments"], Property(step, "arguments") is { ValueKind: JsonValueKind.Object } args ? Copy(args) : new JsonObject())) return null;
                    replay.Add(call);
                    break;
                default: return null;
            }
        }
        return callIndex == calls.Count && text.ToString() == string.Concat(output.Select(part => (string?)part?["text"])) ? replay : null;
    }
}
