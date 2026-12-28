using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OrqAgentRuntime;

public sealed partial class OrqAgentRuntimeProvider
{
    private sealed record Frame(Turn Turn, JsonElement Raw, ChoiceDelta[] Choices, JsonElement Usage, bool Terminal, string? Error);
    private sealed record ChoiceDelta(int Index, Choice State, string? Text, string? Reasoning, string? Finish, ToolDelta[] Tools, JsonElement Raw);
    private sealed record ToolDelta(int Index, ToolState State, string? Arguments, bool Announced);

    private sealed class Turn
    {
        private readonly string fallbackId = Guid.NewGuid().ToString("N");
        private readonly long fallbackTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        private readonly Dictionary<int, Choice> choices = [];
        private readonly Dictionary<string, object?> summary = new(StringComparer.Ordinal);
        internal string? UpstreamId { get; private set; }
        internal string Id => UpstreamId ?? fallbackId;
        internal long? UpstreamCreated { get; private set; }
        internal long Created => UpstreamCreated ?? fallbackTime;
        internal JsonElement Usage => summary.GetValueOrDefault("usage") is JsonElement raw ? raw : default;
        internal JsonElement Summary => Element(summary);
        internal IEnumerable<KeyValuePair<int, Choice>> Choices => choices;

        internal Frame Read(JsonElement input, string key, bool terminal = false, bool error = false)
        {
            if (input.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Orq invoke response.");
            var raw = AgentWireMetadata.Safe(input);
            foreach (var field in raw.EnumerateObject())
                if (field.Value.ValueKind != JsonValueKind.Null || !summary.ContainsKey(field.Name)) summary[field.Name] = field.Value;
            UpstreamId ??= String(raw, "id");
            UpstreamCreated ??= Timestamp(raw, "created");
            var errorText = error || Present(Property(raw, "error")) is not null || String(raw, "code") is { Length: > 0 }
                ? ProviderErrorText.Sanitize(ProviderErrorText.FromJson(raw) ?? String(raw, "message"), [key]) ?? "Orq deployment invocation failed."
                : null;
            var updates = new List<ChoiceDelta>();
            foreach (var item in Array(Property(raw, "choices")))
            {
                var index = Int(item, "index") ?? updates.Count;
                if (!choices.TryGetValue(index, out var state)) choices.Add(index, state = new());
                updates.Add(state.Read(item, index));
            }
            return new(this, raw, [.. updates], Property(raw, "usage"), terminal || errorText is not null || Property(raw, "is_final").ValueKind == JsonValueKind.True, errorText);
        }
    }

    private sealed class Choice
    {
        private string text = "", reasoning = "";
        private readonly Dictionary<int, ToolState> tools = [];
        internal string Text => text;
        internal string Reasoning => reasoning;
        internal string? Signature { get; private set; }
        internal string? Redacted { get; private set; }
        internal string? Finish { get; private set; }
        internal IEnumerable<KeyValuePair<int, ToolState>> Tools => tools;

        internal ChoiceDelta Read(JsonElement choice, int index)
        {
            var message = Property(choice, "delta");
            var delta = message.ValueKind == JsonValueKind.Object;
            if (!delta) message = Property(choice, "message");
            var content = Property(message, "content");
            var textPart = content.ValueKind == JsonValueKind.String ? content.GetString()
                : content.ValueKind == JsonValueKind.Array ? string.Join('\n', Array(content).Select(part =>
                    part.ValueKind == JsonValueKind.String ? part.GetString() : String(part, "text")).Where(value => value is not null)) : null;
            var textDelta = Append(ref text, textPart, delta);
            var reasoningDelta = Append(ref reasoning, String(message, "reasoning") ?? String(message, "reasoning_content"), delta);
            Signature = String(message, "reasoning_signature") ?? Signature;
            Redacted = String(message, "redacted_reasoning") ?? Redacted;
            var toolUpdates = new List<ToolDelta>();
            foreach (var call in Array(Property(message, "tool_calls")))
            {
                var toolIndex = Int(call, "index") ?? toolUpdates.Count;
                if (!tools.TryGetValue(toolIndex, out var tool)) tools.Add(toolIndex, tool = new());
                toolUpdates.Add(tool.Read(call, toolIndex, delta));
            }
            var finish = String(choice, "finish_reason");
            if (finish == Finish) finish = null;
            else if (!string.IsNullOrEmpty(finish)) Finish = finish;
            return new(index, this, textDelta, reasoningDelta, string.IsNullOrEmpty(finish) ? null : finish, [.. toolUpdates], message);
        }
    }

    private sealed class ToolState
    {
        private string arguments = "";
        private readonly string fallbackId = $"call_{Guid.NewGuid():N}";
        private string? id;
        internal string Id => id ?? fallbackId;
        internal string? Name { get; private set; }
        internal string Arguments => arguments.Length == 0 ? "{}" : arguments;

        internal ToolDelta Read(JsonElement call, int index, bool delta)
        {
            var function = Property(call, "function");
            var previousName = Name;
            var previousId = id;
            id ??= String(call, "id");
            Name ??= String(function, "name");
            var textDelta = Append(ref arguments, JsonText(Property(function, "arguments")), delta);
            return new(index, this, textDelta, previousName != Name || previousId != id);
        }
    }

    // Orq's message frames are cumulative, whereas explicit delta frames are already incremental.
    private static string? Append(ref string previous, string? current, bool delta)
    {
        if (string.IsNullOrEmpty(current)) return null;
        if (!delta && current.StartsWith(previous, StringComparison.Ordinal))
        {
            var added = current[previous.Length..];
            previous = current;
            return added.Length == 0 ? null : added;
        }
        if (!delta && previous.StartsWith(current, StringComparison.Ordinal)) return null;
        previous += current;
        return current;
    }

    private static int? Int(JsonElement item, string name) => Property(item, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var value) ? value : null;

    private static object Metadata(string model, JsonElement raw) => new
    {
        deploymentKey = model, raw,
        thread = Present(Property(raw, "thread")) ?? Present(Property(Property(raw, "provider_response"), "thread")),
        retrievals = Present(Property(raw, "retrievals"))
    };

    private static ChatCompletionUsage? ChatUsage(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return null;
        var input = Int(raw, "prompt_tokens") ?? Int(raw, "input_tokens") ?? 0;
        var output = Int(raw, "completion_tokens") ?? Int(raw, "output_tokens") ?? 0;
        var fields = Object(raw);
        fields["prompt_tokens"] = input;
        fields["completion_tokens"] = output;
        fields["total_tokens"] = Int(raw, "total_tokens") ?? (int)Math.Clamp((long)input + output, int.MinValue, int.MaxValue);
        return Element(fields).Deserialize<ChatCompletionUsage>(Json);
    }

    private static ResponseUsage? ResponsesUsage(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return null;
        var input = Int(raw, "input_tokens") ?? Int(raw, "prompt_tokens");
        var output = Int(raw, "output_tokens") ?? Int(raw, "completion_tokens");
        var fields = Object(raw);
        if (input is { } i) fields["input_tokens"] = i;
        if (output is { } o) fields["output_tokens"] = o;
        if (!fields.ContainsKey("total_tokens") && input is { } a && output is { } b) fields["total_tokens"] = (int)Math.Clamp((long)a + b, int.MinValue, int.MaxValue);
        if (Present(Property(raw, "prompt_tokens_details")) is { } prompt) fields.TryAdd("input_tokens_details", prompt);
        if (Present(Property(raw, "completion_tokens_details")) is { } completion) fields.TryAdd("output_tokens_details", completion);
        return Element(fields).Deserialize<ResponseUsage>(ResponseJson.Default);
    }

    private static object[] Citations(JsonElement raw) => Array(Property(raw, "retrievals")).Where(item => item.ValueKind == JsonValueKind.Object)
        .Select((item, index) => (object)new { type = "file_citation", index, file_id = String(item, "id") ?? $"retrieval_{index}",
            filename = String(Property(item, "metadata"), "file_name") ?? String(item, "id") ?? $"Retrieval {index + 1}" }).ToArray();
}
