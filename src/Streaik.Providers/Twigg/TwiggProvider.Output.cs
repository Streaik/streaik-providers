using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Twigg;

internal sealed partial class TwiggProvider
{
    private sealed record Block(string Kind, int Index, string Item, string? CallId = null, string? Name = null)
    {
        public StringBuilder Text { get; } = new();
    }

    private async IAsyncEnumerable<ResponseStreamPart> ReadStreamAsync(HttpResponseMessage upstream, Turn turn,
        [EnumeratorCancellation] CancellationToken ct)
    {
        string? chat = null, run = null;
        AgentResponses? wire = null;
        Block? block = null;
        JsonElement closed = default;
        var events = new List<object>();
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(upstream, ct))
        {
            using var json = JsonDocument.Parse(data);
            var raw = json.RootElement;
            if (name == "run")
            {
                if (wire is not null) throw new JsonException("Duplicate Twigg run event.");
                chat = ChatId(raw, "chat_id");
                CheckChat(turn, chat);
                run = ChatId(raw, "run_id");
                if (Property(raw, "closed_tool_calls") is { ValueKind: JsonValueKind.Array } callIds) closed = callIds.Clone();
                wire = new(turn.Model, Id, run);
                yield return wire.Created();
                continue;
            }
            if (wire is null || chat is null || run is null) throw new JsonException("Missing Twigg run event.");
            switch (name)
            {
                case "config_warnings":
                case "translation_warnings":
                case "compacting":
                    events.Add(new { type = name, data = Safe(raw, turn.Key) });
                    break;
                case "block_start":
                    if (block is not null) throw new JsonException("Overlapping Twigg content blocks.");
                    var index = wire.NextIndex;
                    block = new(RequiredString(raw, "kind"), index, $"{run}_{index}", String(raw, "tool_use_id"), String(raw, "tool_name"));
                    foreach (var part in Begin(wire, block)) yield return part;
                    break;
                case "delta":
                    if (block is null || String(raw, "kind") != (block.Kind == "tool_call" ? "tool_input" : block.Kind))
                        throw new JsonException("Twigg sent a delta outside its content block.");
                    var delta = RequiredString(raw, "text");
                    block.Text.Append(delta);
                    if (delta.Length > 0) yield return Delta(wire, block, delta);
                    break;
                case "block_stop":
                    if (block is null) throw new JsonException("Twigg stopped a content block that was not open.");
                    foreach (var part in End(wire, block)) yield return part;
                    block = null;
                    break;
                case "error":
                    if (block is not null) wire.DiscardLast();
                    var failure = wire.Result("failed", new { chat_id = chat, run_id = run, error = Safe(raw, turn.Key), events });
                    failure.Error = new() { Code = ProviderErrorText.Sanitize(String(raw, "code"), [turn.Key]) ?? "twigg_error",
                        Message = ProviderErrorText.Sanitize(ErrorMessage(raw), [turn.Key]) ?? "Twigg stopped before finishing the turn." };
                    yield return wire.Failed(failure);
                    yield break;
                case "done":
                    if (block is not null)
                    {
                        if (String(raw, "stop_reason") != "aborted") throw new JsonException("Twigg ended with an open content block.");
                        if (block.Kind is "text" or "refusal")
                            foreach (var part in End(wire, block)) yield return part;
                        else wire.DiscardLast();
                    }
                    foreach (var part in wire.Tool(MakeReceipt(turn, chat, run, raw))) yield return part;
                    var result = Terminal(wire, turn.Key, chat, run, raw, events, closed);
                    yield return result.Status == "incomplete" ? wire.Incomplete(result) : wire.Finished(result);
                    yield break;
            }
        }
        throw new IOException("Twigg closed the stream without a terminal event.");
    }

    private static IEnumerable<ResponseStreamPart> Begin(AgentResponses wire, Block block)
    {
        switch (block.Kind)
        {
            case "text":
            case "refusal":
                foreach (var part in wire.StartText(block.Item, refusal: block.Kind == "refusal")) yield return part;
                break;
            case "reasoning": yield return wire.StartReasoning(block.Item); break;
            case "tool_call": yield return wire.StartFunction(Function(block, "")); break;
            default: throw new JsonException("Unknown Twigg content block.");
        }
    }

    private static ResponseStreamPart Delta(AgentResponses wire, Block block, string delta) => block.Kind switch
    {
        "text" => wire.TextDelta(block.Index, delta, block.Item),
        "reasoning" => wire.ReasoningDelta(block.Index, delta, block.Item),
        "refusal" => wire.RefusalDelta(block.Index, delta, block.Item),
        _ => wire.FunctionDelta(block.Index, delta, block.Item)
    };

    private static IEnumerable<ResponseStreamPart> End(AgentResponses wire, Block block)
    {
        var text = block.Text.ToString();
        switch (block.Kind)
        {
            case "text":
                foreach (var part in wire.EndText(block.Index, text, itemId: block.Item)) yield return part;
                break;
            case "reasoning":
                foreach (var part in wire.EndReasoning(block.Index, text, block.Item)) yield return part;
                break;
            case "refusal":
                foreach (var part in wire.EndRefusal(block.Index, text, block.Item)) yield return part;
                break;
            case "tool_call":
                var args = text.Length == 0 ? "{}" : text;
                yield return wire.FunctionDone(block.Index, args, block.Item);
                yield return wire.EndFunction(block.Index, Function(block, args));
                break;
        }
    }

    private static void AddBlock(AgentResponses wire, JsonElement raw, string run)
    {
        var kind = RequiredString(raw, "type");
        var id = $"{run}_{wire.NextIndex}";
        wire.Add(kind switch
        {
            "text" => wire.Message(RequiredString(raw, "text"), itemId: id),
            "refusal" => AgentResponses.Refusal(RequiredString(raw, "text"), id),
            "reasoning" => new ResponseReasoningItem { Id = id, Status = "completed", Summary = [new() { Text = RequiredString(raw, "text") }] },
            "tool_call" => Function(new(kind, wire.NextIndex, id, String(raw, "tool_use_id"), String(raw, "name")), Arguments(raw)),
            _ => throw new JsonException("Unknown Twigg content block.")
        });
    }

    private static string Arguments(JsonElement raw) => Property(raw, "arguments") switch
    {
        { ValueKind: JsonValueKind.Object } args => args.GetRawText(),
        { ValueKind: JsonValueKind.String } args => args.GetString()!, // Twigg preserves malformed/truncated JSON as a string.
        _ => throw new JsonException("Missing Twigg tool arguments.")
    };

    private static ResponseFunctionCallItem Function(Block block, string arguments) => new()
    {
        Id = block.Item, CallId = block.CallId ?? throw new JsonException("Missing Twigg tool call ID."),
        Name = block.Name ?? throw new JsonException("Missing Twigg tool name."), Arguments = arguments, Status = "completed"
    };

    private ResponseMcpCallItem MakeReceipt(Turn turn, string chat, string run, JsonElement raw)
    {
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Property(raw, "pending_tool_calls") is not { ValueKind: JsonValueKind.Array } pending)
            throw new JsonException("Missing Twigg pending tool calls.");
        foreach (var item in pending.EnumerateArray())
            if (!calls.TryAdd(RequiredString(item, "tool_use_id"), String(item, "tool_name") ?? RequiredString(item, "name")))
                throw new JsonException("Duplicate Twigg pending tool call.");
        var state = Element(calls);
        if (Encoding.UTF8.GetByteCount(state.GetRawText()) > 4400) throw new JsonException("Twigg tool calls exceed the protected continuation size limit.");
        return Receipt(chat, null, calls.Count > 0, run: run, model: turn.Model, state: state).Item;
    }

    private static ResponseResult Terminal(AgentResponses wire, string key, string chat, string run, JsonElement raw, List<object> events, JsonElement closed = default)
    {
        var stop = RequiredString(raw, "stop_reason");
        var usage = Property(raw, "usage");
        var terminal = Element(raw.EnumerateObject().Where(field => field.Name is not ("content" or "text"))
            .ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal));
        var metadata = Safe(terminal, key).Deserialize<Dictionary<string, JsonElement>>(Json)!;
        metadata["chat_id"] = Element(chat);
        metadata["run_id"] = Element(run);
        if (events.Count > 0) metadata["events"] = Element(events);
        if (closed.ValueKind != JsonValueKind.Undefined) metadata["closed_tool_calls"] = Safe(closed, key);
        var incomplete = stop is "max_tokens" or "aborted";
        var result = wire.Result(incomplete ? "incomplete" : "completed", metadata, Usage(usage));
        if (incomplete) result.IncompleteDetails = Element(new { reason = stop == "max_tokens" ? "max_output_tokens" : "cancelled" });
        if (Property(terminal, "server_tools") is { ValueKind: JsonValueKind.Object } tools) result.ToolUsage = tools;
        if (String(raw, "cost_currency") == "USD" && ReportedProviderCost.Amount(Property(raw, "cost")) is { } cost)
            (result.Metadata ??= new())["gateway"] = ReportedProviderCost.Gateway(default, cost);
        return result;
    }

    private static ResponseUsage? Usage(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return null;
        var input = Count(raw, "input_tokens");
        var read = Count(raw, "cache_read_tokens");
        var write = Count(raw, "cache_write_tokens");
        var output = Count(raw, "output_tokens");
        var reasoning = Count(raw, "reasoning_tokens");
        var totalInput = input is not null && read is not null && write is not null ? SumTokens(input, read, write) : null;
        return new() { InputTokens = totalInput, OutputTokens = output, TotalTokens = totalInput is not null && output is not null ? SumTokens(totalInput, output) : null,
            InputTokensDetails = new() { CachedTokens = read, CacheWriteTokens = write }, OutputTokensDetails = new() { ReasoningTokens = reasoning }, Raw = raw };
    }
}
