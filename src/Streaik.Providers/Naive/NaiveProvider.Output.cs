using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class NaiveProvider
{
    private const string QuestionPrefix = "naive-question-";

    private sealed record Pending(string Id, string NativeId, bool Question, string Name, JsonElement Arguments, JsonElement Fields)
    {
        internal IEnumerable<ResponseStreamPart> Project(AgentResponses wire) => Question
            ? wire.Function(new() { Id = "fc_" + Id, CallId = Id, Name = EchoProvider.InputRequiredTool, Arguments = Arguments.GetRawText(), Status = "completed" })
            : wire.Approval(new() { Id = Id, ServerLabel = NaiveProvider.Id, Name = Name, Arguments = Arguments.GetRawText() });
    }

    private static IEnumerable<Pending> BuildPending(JsonElement state, string session, string key)
    {
        if (String(state, "stop_reason") is not ("awaiting_approval" or "awaiting_answer")) yield break;
        foreach (var row in Array(Property(state, "pending_actions")))
        {
            if (String(row, "tool_call_id") is not { Length: > 0 and <= 200 } native || Number(row, "parked_seq") is not { } parked) continue;
            var question = String(row, "kind") == "question";
            var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { session, native, parked }, Json)));
            var id = (question ? QuestionPrefix : ApprovalPrefix) + hash;
            var name = Redact(String(row, "name") ?? "Naive tool", key);
            if (!question)
            {
                yield return new(id, native, false, name, Safe(Property(row, "args"), key), default);
                continue;
            }
            var definition = Property(row, "question");
            var fields = Property(definition, "fields");
            var properties = new Dictionary<string, object>(StringComparer.Ordinal);
            var required = new List<string>();
            foreach (var field in Array(fields))
            {
                if (String(field, "key") is not { Length: > 0 } fieldKey || fieldKey.Contains(key, StringComparison.Ordinal)) continue;
                var schema = new Dictionary<string, object?> { ["type"] = "string", ["title"] = Redact(String(field, "label") ?? fieldKey, key) };
                if (String(field, "help") is { } help) schema["description"] = Redact(help, key);
                var choices = Array(Property(field, "options")).Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => Redact(x.GetString()!, key)).ToArray();
                if (Property(field, "multiple").ValueKind == JsonValueKind.True || String(field, "type") == "multiselect")
                {
                    schema["type"] = "array";
                    schema["items"] = choices.Length != 0 && IsFalse(field, "other") ? new { type = "string", @enum = choices } : (object)new { type = "string" };
                }
                else if (choices.Length != 0 && IsFalse(field, "other")) schema["enum"] = choices;
                properties[fieldKey] = schema;
                if (Property(field, "optional").ValueKind != JsonValueKind.True) required.Add(fieldKey);
            }
            if (properties.Count == 0 || String(definition, "prompt") is not { Length: > 0 } prompt) continue;
            yield return new(id, native, true, name, Element(new { mode = "form", message = Redact(prompt, key),
                requestedSchema = new { type = "object", properties, required } }), fields);
        }
    }

    private static (string Path, object Body) Decide(JsonElement state, SessionAgentReference previous,
        ResponseMcpApprovalResponseItem? approval, ResponseFunctionCallOutputItem? answer, Dictionary<string, JsonElement> options, string key)
    {
        var id = approval?.ApprovalRequestId ?? answer?.CallId;
        if (id is null || previous.Approvals?.TryGetValue(id, out var native) != true) throw Stale();
        var active = BuildPending(state, previous.Session, key).SingleOrDefault(x => x.Id == id && x.NativeId == native);
        if (active is null || active.Question != (answer is not null)) throw Stale();
        if (approval is { Approve: { } allow })
        {
            var optionsBody = Property(Element(options), "tool_confirmation");
            if (optionsBody.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
                throw new ProviderRequestException("Naive tool_confirmation must be an object.", 422);
            var body = optionsBody.ValueKind == JsonValueKind.Object ? optionsBody.EnumerateObject()
                .Where(x => x.Name is "reason" or "scope" or "answers" or "model").ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal) : new();
            body["tool_call_id"] = Element(native);
            body["decision"] = Element(allow ? "allow" : "deny");
            if (!allow && body.GetValueOrDefault("scope") is { ValueKind: JsonValueKind.String } scope && scope.GetString() != "call")
                throw new ProviderRequestException("A Naive denial is scoped to the current tool call.", 422);
            return ("/tool_confirmations", body);
        }
        if (answer?.Output is not { Length: > 0 and <= 65536 } output) throw Stale();
        JsonElement submission;
        try { submission = JsonSerializer.Deserialize<JsonElement>(output); }
        catch (JsonException) { throw new ProviderRequestException("Invalid Naive question response.", 422); }
        if (String(submission, "action") != "accept" || Property(submission, "content") is not { ValueKind: JsonValueKind.Object } content)
            throw new ProviderRequestException("Naive requires structured answers to continue. Cancel or interrupt the session to stop instead.", 422);
        var fields = Array(active.Fields).Where(x => String(x, "key") is not null).ToDictionary(x => String(x, "key")!, StringComparer.Ordinal);
        if (content.EnumerateObject().Any(x => !fields.ContainsKey(x.Name) || !IsAnswer(x.Value)) || fields.Any(x =>
            Property(x.Value, "optional").ValueKind != JsonValueKind.True && !content.TryGetProperty(x.Key, out _)))
            throw new ProviderRequestException("Answer each required Naive question field by its key.", 422);
        return ("/answers", new { tool_call_id = native, answers = content });

        static bool IsAnswer(JsonElement value) => value.ValueKind == JsonValueKind.String
            || value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String);
    }

    private static ResponseUsage? Usage(JsonElement tokens, JsonElement raw, string key)
    {
        if (tokens.ValueKind != JsonValueKind.Object) return null;
        int? Count(string name) => Number(tokens, name) is <= int.MaxValue and { } value ? (int)value : null;
        var input = Count("input");
        var output = Count("output");
        return new() { InputTokens = input, OutputTokens = output, TotalTokens = SumTokens(input, output),
            InputTokensDetails = new() { CachedTokens = Count("cache_read"), CacheWriteTokens = Count("cache_write") },
            OutputTokensDetails = new() { ReasoningTokens = Count("reasoning") },
            Raw = Safe(Element(new { token_usage = tokens, consumed_micro_usd = Number(raw, "consumed_micro_usd"),
                active_seconds = Property(raw, "active_seconds").ValueKind == JsonValueKind.Number ? Property(raw, "active_seconds") : Element<object?>(null),
                tool_calls = Number(raw, "tool_calls") }), key) };
    }

    private sealed class TurnOutput(AgentResponses wire, string key)
    {
        private readonly Dictionary<string, (int Index, string Id, string Name, JsonElement Args)> calls = new(StringComparer.Ordinal);
        private readonly StringBuilder text = new();
        private int index;
        private string? textId;
        private int emitted;

        internal IEnumerable<ResponseStreamPart> Project(string type, JsonElement data)
        {
            if (type is "message.delta" or "message.completed")
            {
                if (String(data, "role") is "user" or "system" || String(data, "from") == "platform") yield break;
                if (String(data, "content") is { Length: > 0 } content)
                {
                    if (type == "message.delta")
                    {
                        if (text.Length + content.Length > 4_000_000) throw new IOException("Naive message exceeds the size limit.");
                        text.Append(content);
                    }
                    else if (text.Length == 0) text.Append(content);
                    else if (content.StartsWith(text.ToString(), StringComparison.Ordinal)) text.Append(content.AsSpan(text.Length));
                    foreach (var part in FlushText(type == "message.completed")) yield return part;
                }
                else if (type == "message.completed") foreach (var part in FlushText(true)) yield return part;
                yield break;
            }

            if (type == "session.retrying")
            {
                foreach (var part in FlushText(true)) yield return part;
                foreach (var part in CloseCalls("failed")) yield return part;
                yield break;
            }
            if (type is not ("tool.started" or "tool.completed") || String(data, "tool_call_id") is not { } native) yield break;
            if (type == "tool.started")
            {
                var id = "naive-tool-" + Guid.NewGuid().ToString("N");
                var name = Redact(String(data, "name") ?? "Naive tool", key);
                var args = Safe(Property(data, "args"), key);
                if (calls.TryAdd(native, (wire.NextIndex, id, name, args)))
                    yield return wire.StartTool(new() { Id = id, Name = name, ServerLabel = Id, Arguments = args.GetRawText(), Status = "in_progress" });
            }
            else
            {
                var failed = Property(data, "is_error").ValueKind == JsonValueKind.True;
                var result = Safe(data, key);
                if (calls.Remove(native, out var call))
                    yield return wire.EndTool(call.Index, AgentWireMetadata.Activity(Id, call.Id, call.Name, result, call.Args, failed));
                else foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, "naive-tool-" + Guid.NewGuid().ToString("N"),
                    Redact(String(data, "name") ?? "Naive tool", key), result, failed: failed))) yield return part;
            }
        }

        internal IEnumerable<ResponseStreamPart> Close()
        {
            foreach (var part in FlushText(true)) yield return part;
            foreach (var part in CloseCalls("incomplete")) yield return part;
        }

        private IEnumerable<ResponseStreamPart> CloseCalls(string status)
        {
            foreach (var call in calls.Values)
                yield return wire.EndTool(call.Index, new() { Id = call.Id, Name = call.Name, ServerLabel = Id, Arguments = call.Args.GetRawText(), Status = status });
            calls.Clear();
        }

        private IEnumerable<ResponseStreamPart> FlushText(bool close)
        {
            if (text.Length == 0) yield break;
            var visible = AgentWireMetadata.VisibleText(text.ToString(), key, close);
            if (visible.Length > emitted)
            {
                if (textId is null)
                {
                    textId = "msg_" + Guid.NewGuid().ToString("N");
                    index = wire.NextIndex;
                    foreach (var part in wire.StartText(textId)) yield return part;
                }
                yield return wire.TextDelta(index, visible[emitted..], textId);
                emitted = visible.Length;
            }
            if (!close) yield break;
            if (textId is not null)
                foreach (var part in wire.EndText(index, visible, itemId: textId)) yield return part;
            (textId, emitted) = (null, 0);
            text.Clear();
        }
    }
}
