using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GoogleGeminiProvider
{
    internal const string InteractionReplayKey = "googleInteractionsReplay";
    internal const string InteractionReplayMediaKey = "googleInteractionsReplayMedia";
    internal const string InteractionHostedActivityKey = "googleInteractionsHostedActivity";
    private const string MediaSlot = "streaik_replay_media";

    internal sealed class InteractionChatSteps
    {
        private readonly SortedDictionary<int, JsonObject> steps = [];
        private readonly Dictionary<int, StringBuilder> arguments = [];
        private readonly Dictionary<int, List<OutputContent>> content = [];
        private long mediaChars;

        private sealed record OutputContent(JsonObject Part, StringBuilder? Text = null, List<JsonElement>? Fragments = null);

        public JsonElement? HostedStep(JsonElement item)
            => Property(item, "index") is { ValueKind: JsonValueKind.Number } slot && slot.TryGetInt32(out var index)
                && steps.TryGetValue(index, out var step) && IsInternalToolStep((string?)step["type"])
                    ? JsonSerializer.SerializeToElement(step, Json) : null;

        public void Observe(JsonElement item, string? type)
        {
            if (Property(item, "index") is not { ValueKind: JsonValueKind.Number } slot || !slot.TryGetInt32(out var index)) return;
            if ((type is "step.start" or "step.stop") && Property(item, "step") is { ValueKind: JsonValueKind.Object } step)
            {
                if (!steps.TryGetValue(index, out var current)) steps[index] = (JsonObject)Copy(step)!;
                else MergeStep(current, step);
            }
            if (type != "step.delta") return;
            var delta = Property(item, "delta");
            var kind = String(delta, "type");
            switch (kind)
            {
                case "arguments_delta" when String(delta, "arguments") is { } args:
                    if (!arguments.TryGetValue(index, out var buffer)) arguments[index] = buffer = new();
                    buffer.Append(args);
                    break;
                case "thought_signature" when String(delta, "signature") is { Length: > 0 } thoughtSignature:
                    Step(index, "thought")["signature"] = thoughtSignature;
                    break;
                case "thought_summary" when Property(delta, "content") is { ValueKind: JsonValueKind.Object } summary:
                    var thought = Step(index, "thought");
                    if (thought["summary"] is not JsonArray summaries) thought["summary"] = summaries = [];
                    summaries.Add(Copy(summary));
                    break;
                case "text" when String(delta, "text") is { Length: > 0 } chunk:
                    var parts = Content(index);
                    if (parts.LastOrDefault()?.Text is not { } text)
                        parts.Add(new(new JsonObject { ["type"] = "text" }, text = new()));
                    text.Append(chunk);
                    break;
                case "image" or "document":
                    Content(index).Add(new((JsonObject)Copy(delta)!));
                    break;
                case "text_annotation_delta" or "image_annotation_delta":
                    var target = Content(index).LastOrDefault(entry => (string?)entry.Part["type"] == (kind == "text_annotation_delta" ? "text" : "image"));
                    var part = target?.Part ?? (Step(index, "model_output")["content"] as JsonArray)?.OfType<JsonObject>()
                        .LastOrDefault(entry => (string?)entry["type"] == (kind == "text_annotation_delta" ? "text" : "image"));
                    if (part is not null && Copy(Property(delta, "annotations")) is JsonArray annotations)
                        AppendAnnotations(part, annotations);
                    break;
                case "audio" or "video" when String(delta, "data") is { Length: > 0 } data:
                    mediaChars += data.Length;
                    if (mediaChars > InlineLimit * 4L / 3 + 8) throw InvalidChatMedia();
                    var media = Content(index);
                    var previous = media.FindLast(entry => (string?)entry.Part["type"] == kind);
                    if (previous?.Fragments is not { } fragments)
                        media.Add(new(new JsonObject { ["type"] = kind }, Fragments: fragments = []));
                    fragments.Add(delta);
                    break;
                case "audio" or "video":
                    Content(index).Add(new((JsonObject)Copy(delta)!));
                    break;
                default:
                    // Native tool deltas carry step fields, not content. Keep the start's IDs and
                    // copy the remaining provider fields, including signatures and rich results.
                    if (kind == "function_call" || IsInternalToolStep(kind)) MergeStep(Step(index, kind!), delta);
                    break;
            }
        }

        public JsonElement[] Complete(JsonElement result)
        {
            var terminal = Array(Property(result, "steps")).ToArray();
            var observed = steps.ToArray();
            foreach (var (index, step) in observed)
                if (content.TryGetValue(index, out var parts))
                {
                    var streamed = new JsonArray(parts.Select(entry =>
                    {
                        if (entry.Fragments is { } fragments) return JoinChatMedia((string)entry.Part["type"]!, fragments);
                        if (entry.Text is { } text) entry.Part["text"] = text.ToString();
                        return entry.Part;
                    }).ToArray<JsonNode?>());
                    step["content"] = step["content"] is JsonArray prior ? MergeContent(prior, streamed) : streamed;
                }

            var merged = new List<JsonElement>();
            var cursor = 0;
            var unmatched = new List<JsonElement>();
            foreach (var canonical in terminal)
            {
                var best = -1;
                var score = 0;
                for (var i = cursor; i < observed.Length; i++)
                {
                    var candidate = MatchStep(observed[i].Value, canonical);
                    if (candidate > score) { best = i; score = candidate; }
                }
                if (best < 0) { unmatched.Add(canonical); continue; }
                while (cursor < best) merged.Add(Finish(observed[cursor++]));
                merged.AddRange(unmatched);
                unmatched.Clear();
                merged.Add(Finish(observed[cursor++], canonical));
            }
            while (cursor < observed.Length) merged.Add(Finish(observed[cursor++]));
            merged.AddRange(unmatched);
            return merged.ToArray();

            JsonElement Finish(KeyValuePair<int, JsonObject> entry, JsonElement canonical = default)
            {
                var (index, step) = entry;
                if (canonical.ValueKind == JsonValueKind.Object) MergeStep(step, canonical);
                // Deltas are the full arguments, not a suffix of the JSON at step.start.
                var finalArgs = Property(canonical, "arguments");
                if (arguments.TryGetValue(index, out var args) && args.Length > 0
                    && (finalArgs.ValueKind != JsonValueKind.Object || !finalArgs.EnumerateObject().Any()))
                    step["arguments"] = ParseArguments(args.ToString());
                return JsonSerializer.SerializeToElement(step, Json);
            }
        }

        private static int MatchStep(JsonObject observed, JsonElement canonical)
        {
            if ((string?)observed["type"] != String(canonical, "type")) return 0;
            var id = String(canonical, "id") ?? String(canonical, "call_id");
            var observedId = (string?)observed["id"] ?? (string?)observed["call_id"];
            if (id is not null && observedId is not null) return id == observedId ? 3 : 0;
            if (String(canonical, "signature") is { } signature && (string?)observed["signature"] is { } observedSignature)
                return signature == observedSignature ? 3 : 0;
            if (observed["content"] is JsonArray { Count: > 0 } parts && Copy(Property(canonical, "content")) is JsonArray { Count: > 0 } final)
                return final.Any(part => parts.Any(prior => SameBlock(part, prior))) ? 2 : 0;
            return 1;
        }

        private JsonObject Step(int index, string type)
            => steps.TryGetValue(index, out var step) ? step : steps[index] = new JsonObject { ["type"] = type };

        private List<OutputContent> Content(int index)
        {
            Step(index, "model_output");
            return content.TryGetValue(index, out var parts) ? parts : content[index] = [];
        }

        private static void MergeStep(JsonObject step, JsonElement snapshot)
        {
            foreach (var field in snapshot.EnumerateObject())
            {
                if (field.Value.ValueKind == JsonValueKind.Null) continue;
                var value = Copy(field.Value);
                step[field.Name] = field.Name is "content" or "summary" && value is JsonArray final && step[field.Name] is JsonArray prior
                    ? MergeContent(final, prior) : value;
            }
        }

        // A terminal snapshot can be sparse even within a modality. Align individual content
        // blocks, retaining any unmatched deltas before their next known neighbor.
        private static JsonArray MergeContent(JsonArray preferred, JsonArray fallback)
        {
            // SSE has no content index for adjacent text deltas. When the final output
            // supplies the same text in distinct blocks, use its original boundaries.
            if (preferred.Count > 1 && fallback is [JsonObject single] && (string?)single["type"] == "text"
                && preferred.All(part => part is JsonObject field && (string?)field["type"] == "text")
                && string.Concat(preferred.Select(part => (string?)part?["text"])) == (string?)single["text"])
                return preferred;
            var merged = new JsonArray();
            var next = 0;
            foreach (var current in preferred)
            {
                var match = next;
                while (match < fallback.Count && !SameBlock(current, fallback[match])) match++;
                if (match == fallback.Count || current is not JsonObject final || fallback[match] is not JsonObject prior)
                {
                    merged.Add(current?.DeepClone());
                    continue;
                }
                while (next < match) merged.Add(fallback[next++]?.DeepClone());
                next++;
                var block = (JsonObject)prior.DeepClone();
                foreach (var (key, value) in final)
                {
                    if (value is null && block.ContainsKey(key)) continue;
                    if (key == "text" && (string?)block[key] is { } text && (string?)value is { } terminal && text.Length > terminal.Length) continue;
                    if (key == "annotations" && value is JsonArray annotations) AppendAnnotations(block, annotations);
                    else block[key] = value?.DeepClone();
                }
                merged.Add(block);
            }
            while (next < fallback.Count) merged.Add(fallback[next++]?.DeepClone());
            return merged;
        }

        private static bool SameBlock(JsonNode? first, JsonNode? second)
        {
            if (first is not JsonObject a || second is not JsonObject b || (string?)a["type"] != (string?)b["type"]) return false;
            if ((string?)a["type"] == "text")
            {
                var x = (string?)a["text"] ?? "";
                var y = (string?)b["text"] ?? "";
                return x.StartsWith(y, StringComparison.Ordinal) || y.StartsWith(x, StringComparison.Ordinal);
            }
            if (a["data"] is not null && b["data"] is not null) return JsonNode.DeepEquals(a["data"], b["data"]);
            if (a["uri"] is not null && b["uri"] is not null) return JsonNode.DeepEquals(a["uri"], b["uri"]);
            return (string?)a["type"] is "audio" or "video" || JsonNode.DeepEquals(a, b);
        }

        private static void AppendAnnotations(JsonObject block, JsonArray annotations)
        {
            if (block["annotations"] is not JsonArray values) block["annotations"] = values = [];
            foreach (var annotation in annotations)
                if (!values.Any(value => JsonNode.DeepEquals(value, annotation))) values.Add(annotation?.DeepClone());
        }
    }

    internal static Dictionary<string, JsonElement>? CaptureInteractionReplay(string model, JsonElement[] steps)
    {
        // The generated bytes are delivered separately. Do not duplicate them in reasoning metadata
        // or replay a partial signed turn without its media. Explicit media input is independent.
        if (steps.Any(step => String(step, "type") == "model_output"
            && Array(Property(step, "content")).Any(part => String(part, "type") is "image" or "audio" or "video"))) return null;
        var replay = steps.Where(IsReplayStep).ToArray();
        if (!replay.Any(step => String(step, "type") == "thought" || IsInternalToolStep(String(step, "type")))
            && replay.Length < 2)
            return null;
        return new() { [InteractionReplayKey] = JsonSerializer.SerializeToElement(new { model, steps = replay }, Json) };
    }

    private static Dictionary<string, JsonElement>? CaptureInteractionReplay(string model, JsonElement[] steps, out JsonElement? media)
    {
        media = null;
        var replay = new JsonArray();
        var files = new List<object>();
        var hasMedia = false;
        long length = 0;
        foreach (var step in steps.Where(IsReplayStep))
        {
            var native = (JsonObject)Copy(step)!;
            if (String(step, "type") == "model_output" && native["content"] is JsonArray output)
            {
                foreach (var part in output.OfType<JsonObject>())
                {
                    var type = (string?)part["type"];
                    if (type is not ("image" or "audio" or "video" or "document") || (string?)part["data"] is not { Length: > 0 } data) continue;
                    if ((length += data.Length) > InlineLimit * 4L / 3 + 8) throw InvalidChatMedia();
                    var mime = (string?)part["mime_type"];
                    string? codec = null;
                    if (type != "image")
                    {
                        var projection = ReplayChatMedia(type, mime, data, JsonSerializer.SerializeToElement(part, Json));
                        (mime, data, codec) = projection;
                        files.Add(new { type, mediaType = mime, data });
                    }
                    if (mime is null) throw InvalidChatMedia();
                    var slot = new JsonObject { ["mime_type"] = mime, ["digest"] = MediaDigest(data) };
                    if (codec is not null) slot["codec"] = codec;
                    part[MediaSlot] = slot;
                    part.Remove("data");
                    hasMedia = true;
                }
            }
            replay.Add(native);
        }
        if (files.Count > 0) media = JsonSerializer.SerializeToElement(files, Json);
        if (!hasMedia && replay.Count == 0) return null;
        return new() { [InteractionReplayKey] = JsonSerializer.SerializeToElement(new { model, steps = replay, media = hasMedia }, Json) };
    }

    private static bool IsReplayStep(JsonElement step) => String(step, "type") is "thought" or "model_output" or "function_call"
        || IsInternalToolStep(String(step, "type"));

    internal static bool HasReplayMedia(JsonElement snapshot) => Property(snapshot, "media").ValueKind == JsonValueKind.True;

    private static string MediaDigest(string data) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data)));

    internal static bool IsInternalToolStep(string? type) => type is
        "tool_search_call" or "tool_search_result" or "mcp_server_tool_call" or "mcp_server_tool_result"
        or "google_search_call" or "google_search_result" or "google_maps_call" or "google_maps_result"
        or "file_search_call" or "file_search_result" or "url_context_call" or "url_context_result"
        or "code_execution_call" or "code_execution_result" or "processing_call" or "processing_result";

    // A returned snapshot supplies native thought steps and boundaries, never extra client calls or results.
    // The original UI message and its checked approvals still own the text and function call arguments.
    private static List<JsonNode>? TryReplayInteractionRound(JsonElement snapshot, string model, JsonArray output, List<JsonObject> calls, JsonElement media)
    {
        try { return ReadReplayInteractionRound(snapshot, model, output, calls, media); }
        catch (InvalidOperationException) { return null; } // JSON fields from saved conversations are untrusted.
    }

    private static List<JsonNode>? ReadReplayInteractionRound(JsonElement snapshot, string model, JsonArray output, List<JsonObject> calls, JsonElement media)
    {
        if (String(snapshot, "model") != model || Property(snapshot, "steps") is not { ValueKind: JsonValueKind.Array } steps
            || output.Any(part => (string?)part?["type"] != "text")) return null;
        var replay = new List<JsonNode>();
        var text = new StringBuilder();
        var callIndex = 0;
        var internalCalls = new HashSet<(string Type, string Id)>();
        var payloads = Array(media).ToLookup(part => String(part, "type"), StringComparer.Ordinal)
            .ToDictionary(group => group.Key ?? "", group => new Queue<JsonElement>(group), StringComparer.Ordinal);
        foreach (var step in Array(steps))
        {
            var type = String(step, "type");
            switch (type)
            {
                case "thought":
                    replay.Add(Copy(step)!);
                    break;
                case not null when IsInternalToolStep(type) && type.EndsWith("_call", StringComparison.Ordinal):
                    if (String(step, "id") is not { Length: > 0 } id || !internalCalls.Add((type, id))
                        || type == "tool_search_call" && String(step, "signature") is not { Length: > 0 }) return null;
                    replay.Add(Copy(step)!);
                    break;
                case not null when IsInternalToolStep(type) && type.EndsWith("_result", StringComparison.Ordinal):
                    var callType = type[..^7] + "_call";
                    if (String(step, "call_id") is not { Length: > 0 } callId || !internalCalls.Remove((callType, callId))
                        || type == "tool_search_result" && String(step, "signature") is not { Length: > 0 }) return null;
                    replay.Add(Copy(step)!);
                    break;
                case "model_output":
                    var native = (JsonObject)Copy(step)!;
                    if (native["content"] is JsonArray content)
                    foreach (var part in content)
                    {
                        if (part is not JsonObject block) return null;
                        switch ((string?)block["type"])
                        {
                            case "text" when (string?)block["text"] is { } value: text.Append(value); break;
                            case "image" or "audio" or "video" or "document" when block[MediaSlot] is JsonObject slot:
                                var kind = (string)block["type"]!;
                                if (!HasReplayMedia(snapshot) || !payloads.TryGetValue(kind, out var queue) || !queue.TryDequeue(out var payload)
                                    || String(payload, "mime_type") != (string?)slot["mime_type"] || String(payload, "data") is not { Length: > 0 } data
                                    || data.Length > InlineLimit * 4L / 3 + 8 || MediaDigest(data) != (string?)slot["digest"]
                                    || !TryRestoreChatMedia(data, (string?)slot["codec"], out var restored)) return null;
                                block.Remove(MediaSlot);
                                block["data"] = restored;
                                break;
                            case "image" or "audio" or "video" or "document" when block["data"] is null && (string?)block["uri"] is { Length: > 0 }: break;
                            default: return null;
                        }
                    }
                    replay.Add(native);
                    break;
                case "function_call" when callIndex < calls.Count:
                    var call = calls[callIndex++];
                    if (String(step, "id") != (string?)call["id"] || String(step, "name") != (string?)call["name"]
                        || String(step, "signature") != (string?)call["signature"]
                        || !JsonNode.DeepEquals(call["arguments"], Property(step, "arguments") is { ValueKind: JsonValueKind.Object } args ? Copy(args) : new JsonObject())) return null;
                    replay.Add(Copy(step)!);
                    break;
                default: return null;
            }
        }
        return callIndex == calls.Count && payloads.Values.All(queue => queue.Count == 0)
            && text.ToString() == string.Concat(output.Select(part => (string?)part?["text"])) ? replay : null;
    }
}
