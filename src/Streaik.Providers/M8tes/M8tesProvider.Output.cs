using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class M8tesProvider
{
    private const int FileLimit = 32 * 1024 * 1024;

    private static (string? Text, List<EmbeddedAttachment> Files) ReadMessage(ResponseInputMessage? user, string? plain)
    {
        var files = new List<EmbeddedAttachment>();
        if (user?.Content.Parts is not { } parts) return (user?.Content.Text ?? plain, files);
        var text = new List<string>();
        long remaining = FileLimit;
        foreach (var part in parts)
        {
            if (part is InputTextPart t) { text.Add(t.Text); continue; }
            var (data, name) = part switch
            {
                InputFilePart { FileId: null, FileUrl: null, FileData: { } inline } file => (inline, file.Filename),
                InputImagePart { ImageUrl: { } image } => (image, null),
                _ => throw new ProviderRequestException("M8tes attachments require inline base64 files or images.", 422)
            };
            if (data.Length > remaining * 4 / 3 + 256) throw new ProviderRequestException("M8tes attachments exceed the upload limit.", 413);
            name = Filename(name ?? $"attachment-{files.Count + 1}");
            var attachment = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                ? EmbeddedAttachment.FromDataUrl(data, name) : EmbeddedAttachment.FromBase64(data, null, name);
            remaining -= attachment.Bytes.Length;
            if (remaining < 0 || attachment.Bytes.Length == 0) throw new ProviderRequestException("M8tes attachments are oversized or empty.", 413);
            files.Add(attachment);
        }
        return (string.Join('\n', text), files);
    }

    private static async Task<JsonElement> SubmitAsync(Turn turn, string path, Dictionary<string, JsonElement> payload,
        List<EmbeddedAttachment> files, string? idempotency, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, files.Count == 0 ? path : path + "/with-files");
        NativeHttp.Bearer(turn.Key)(message.Headers);
        message.Headers.Accept.ParseAdd("application/json");
        if (idempotency is not null) message.Headers.Add("Idempotency-Key", idempotency);
        NativeHttp.ApplyHeaders(message, turn.Headers);
        if (files.Count == 0) message.Content = JsonContent.Create(payload, options: Json);
        else
        {
            var multipart = new MultipartFormDataContent();
            message.Content = multipart;
            multipart.Add(new StringContent(JsonSerializer.Serialize(payload, Json), Encoding.UTF8), "payload");
            foreach (var file in files)
            {
                var content = new ByteArrayContent(file.Bytes);
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(file.MediaType);
                multipart.Add(content, "files", file.Filename);
            }
        }
        using var response = await NativeHttp.SendAsync(turn.Client, message, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static async IAsyncEnumerable<ResponseStreamPart> ReadResultAsync(Turn turn, LiveOutput live, [EnumeratorCancellation] CancellationToken ct)
    {
        var wire = live.Wire;
        turn.Outcome = await GetAsync(turn, turn.Path + "/outcome", ct);
        var cursor = turn.Baseline;
        while (true)
        {
            var page = Rows(await GetAsync(turn, $"{turn.Path}/messages?after_sequence={Index(cursor)}&limit=500", ct)).ToArray();
            turn.Messages.AddRange(page.Where(item => Integer(item, "sequence") is { } sequence ? sequence > cursor : !turn.Followup));
            if (page.Length < 500) break;
            var next = page.Max(item => Integer(item, "sequence") ?? 0);
            if (next <= cursor) throw new JsonException("M8tes message pagination did not advance.");
            cursor = next;
        }

        var data = Property(turn.Run, "output_data");
        if (data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null && turn.Outcome is { } outcome) data = Property(outcome, "output_data");
        var structuredOutput = turn.Structured && data.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
        var hasText = false;
        var tools = new Dictionary<string, (JsonElement Input, JsonElement Result)>(StringComparer.Ordinal);
        foreach (var message in turn.Messages)
        {
            var assistant = String(message, "role") == "assistant";
            if (Property(message, "content_blocks") is not { ValueKind: JsonValueKind.Array } blocks)
            {
                if (!structuredOutput && assistant && String(message, "content") is { Length: > 0 } content)
                {
                    hasText = true;
                    foreach (var part in live.PersistedText(content)) yield return part;
                }
                continue;
            }
            foreach (var block in Array(blocks))
                switch (String(block, "type"))
                {
                    case "text" when assistant && !structuredOutput && String(block, "text") is { Length: > 0 } text:
                        hasText = true;
                        foreach (var part in live.PersistedText(text)) yield return part;
                        break;
                    case "thinking" or "reasoning" when (String(block, "thinking") ?? String(block, "reasoning")) is { Length: > 0 } thinking:
                        foreach (var part in live.PersistedReasoning(thinking, block)) yield return part;
                        break;
                    case "tool_use" when Scalar(block, "id") is { } id:
                        tools[id] = (block, tools.GetValueOrDefault(id).Result);
                        break;
                    case "tool_result" when Scalar(block, "tool_use_id") is { } id:
                        tools[id] = (tools.GetValueOrDefault(id).Input, block);
                        break;
                }
        }
        if (structuredOutput)
            foreach (var part in wire.Text(Visible(data.GetRawText(), turn))) yield return part;
        else if (!hasText)
        {
            var fallback = turn.Followup ? String(turn.Outcome ?? default, "summary") : String(turn.Run, "output") ?? String(turn.Outcome ?? default, "summary");
            if (fallback is { Length: > 0 } && (!turn.Followup || fallback != turn.PreviousOutput))
                foreach (var part in live.PersistedText(fallback)) yield return part;
        }
        foreach (var (id, (input, result)) in tools)
        {
            var item = ToolActivity(turn, id, input, result);
            if (live.ToolResults.Add(id)) foreach (var part in wire.Tool(item)) yield return part;
        }

        if (turn.Status is "paused" or "awaiting_approval")
        {
            turn.Permissions = await GetAsync(turn, turn.Path + "/permissions", ct);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var gate in Rows(turn.Permissions.Value))
            {
                if (String(gate, "status") != "pending" || Scalar(gate, "request_id") is not { } id || !Identifier(id) || !seen.Add(id)) continue;
                var approval = new ResponseMcpApprovalRequestItem { Id = ApprovalId(turn.RunId, id), ServerLabel = Id, Name = ApprovalTool,
                    Arguments = Safe(Element(new { tool_name = String(gate, "tool_name"), tool_input = Optional(gate, "tool_input") }), turn.Key).GetRawText() };
                foreach (var part in wire.Approval(approval)) yield return part;
            }
        }
        if (turn.Status is "completed" or "closed")
        {
            turn.Files = Optional(turn.Run, "files") ?? await GetAsync(turn, turn.Path + "/files", ct);
            var remaining = FileLimit;
            foreach (var file in Rows(turn.Files.Value))
            {
                var name = Filename(String(file, "name") ?? throw new JsonException("M8tes file manifest omitted the name."));
                using var request = new HttpRequestMessage(HttpMethod.Get, turn.Path + "/files/" + Uri.EscapeDataString(name) + "/download");
                NativeHttp.Bearer(turn.Key)(request.Headers);
                using var response = await NativeHttp.SendAsync(turn.Client, request, ct);
                if (remaining <= 0 || response.Content.Headers.ContentLength > remaining)
                    throw new ProviderRequestException("M8tes files exceed the inline limit.", 413);
                await response.Content.LoadIntoBufferAsync(remaining, ct);
                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                remaining -= bytes.Length;
                var inline = AgentWireMetadata.InlineFile(Id, Convert.ToBase64String(bytes), response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
                    Safe(file, turn.Key));
                foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, "m8tes-file-" + Guid.NewGuid().ToString("N"), "m8tes_run_file", inline))) yield return part;
            }
        }
    }

    private static ResponseMcpCallItem ToolActivity(Turn turn, string id, JsonElement input, JsonElement result)
        => AgentWireMetadata.Activity(Id, "m8tes-tool-" + Visible(id, turn), Visible(String(input, "name") ?? "m8tes_tool", turn),
            Safe(Optional(result, "result") ?? Optional(result, "content") ?? Element((object?)null), turn.Key),
            Safe(Optional(input, "input") ?? Element(new { }), turn.Key), Property(result, "is_error").ValueKind == JsonValueKind.True);

    private static string Filename(string name) => string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Any(c => c is '/' or '\\' || char.IsControl(c))
        ? throw new ProviderRequestException("M8tes requires a plain attachment filename.") : name;

    private static JsonElement? Optional(JsonElement value, string name) => Property(value, name) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } found ? found : null;

    private static ResponseUsage? Usage(JsonElement run, JsonElement? outcome)
    {
        var usage = Optional(run, "usage") ?? Optional(outcome ?? default, "usage") ?? outcome ?? default;
        var input = Count("input_tokens");
        var output = Count("output_tokens");
        return input is null && output is null ? null : new() { InputTokens = input, OutputTokens = output, TotalTokens = Count("total_tokens") ?? SumTokens(input, output) };
        int? Count(string name) => Integer(usage, name) is >= 0 and <= int.MaxValue and var count ? (int)count : null;
    }

    private static async IAsyncEnumerable<ResponseStreamPart> ReadLiveAsync(LiveOutput live, [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = live.Turn;
        string? currentMessage = null;
        bool? currentTurn = null;
        await using var frames = LiveFrames(turn, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            bool next;
            try { next = await frames.MoveNextAsync(); }
            catch (Exception error) when (!ct.IsCancellationRequested && error is IOException or HttpRequestException or OperationCanceledException)
            { break; } // Never resubmit the run. Reconcile from its authoritative resource below.
            if (!next) break;
            var (name, id, data) = frames.Current;
            if (data == "[DONE]") break;
            var raw = ParseFrame(data);
            if (raw.ValueKind != JsonValueKind.Object)
            {
                if (!turn.Followup) live.Remember(name, id, Element(data));
                continue;
            }
            var kind = String(raw, "type") ?? name;
            if (kind is "heartbeat" or "ping") continue;
            var message = Property(raw, "message");
            var sequence = Sequence(raw) ?? Sequence(message) ?? Sequence(Property(raw, "event_metadata"));
            var messageId = Scalar(raw, "message_id") ?? Scalar(message, "id");
            var matches = !turn.Followup || (sequence is { } number ? number > turn.Baseline
                : messageId is not null ? live.CurrentMessages.Contains(messageId) : currentTurn == true);
            if (kind == "message_start")
            {
                currentMessage = messageId;
                currentTurn = matches;
            }
            if (!matches) continue; // The feed can replay earlier turns or send uncorrelated frames.
            if (messageId is not null) live.CurrentMessages.Add(messageId);
            var identity = id ?? Scalar(raw, "event_id");
            var deltaSequence = Scalar(raw, "delta_sequence");
            var dedup = identity is not null ? $"event:{identity}:{kind}"
                : deltaSequence is not null ? $"delta:{messageId ?? currentMessage}:{Scalar(raw, "index")}:{deltaSequence}" : null;
            if (dedup is not null && !live.EventIds.Add(dedup)) continue;
            live.Remember(name, id, raw);
            if (kind == "done") break;
            foreach (var part in live.Accept(kind, messageId ?? currentMessage, raw)) yield return part;
            if (kind == "message_stop") { currentMessage = null; currentTurn = null; }
        }
        turn.Run = await FetchRunAsync(turn, ct);
    }

    private static async IAsyncEnumerable<(string? Event, string? Id, string Data)> LiveFrames(Turn turn, [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = SseGet(turn.Path + "/stream", turn.Key);
        using var response = await turn.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.Conflict) yield break; // Another subscriber owns the live feed.
        await NativeHttp.EnsureSuccessAsync(response, request, turn.Client.DefaultRequestHeaders, ct);
        await foreach (var frame in NativeHttp.ReadSseFramesAsync(response, ct)) yield return frame;
    }

    private static long? Sequence(JsonElement value) => Integer(value, "sequence") ?? Integer(value, "sequence_number") ?? Integer(value, "message_sequence");
    private static JsonElement ParseFrame(string data)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(data); }
        catch (JsonException) { return default; }
    }

    private sealed class LiveOutput(AgentResponses wire, Turn turn)
    {
        private readonly Dictionary<(string?, string), Block> blocks = new();
        private readonly List<Block> opened = [];
        private readonly Dictionary<string, JsonElement> toolInputs = new(StringComparer.Ordinal);
        private readonly Queue<string> text = new(), reasoning = new();
        private int frameBytes;
        internal AgentResponses Wire => wire;
        internal Turn Turn => turn;
        internal HashSet<string> EventIds { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> CurrentMessages { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> ToolResults { get; } = new(StringComparer.Ordinal);
        internal List<JsonElement> Frames { get; } = [];

        internal void Remember(string? name, string? id, JsonElement raw)
        {
            if (Frames.Count < 256 && (frameBytes += raw.GetRawText().Length) <= 256 * 1024) Frames.Add(Element(new { @event = name, id, data = raw }));
        }

        internal IEnumerable<ResponseStreamPart> Accept(string? kind, string? message, JsonElement raw)
        {
            var start = Property(raw, "content_block");
            var delta = Property(raw, "delta");
            var index = Scalar(raw, "index") ?? Scalar(raw, "block_index");
            var blockId = Scalar(raw, "block_id") ?? Scalar(start, "id") ?? Scalar(raw, "id");
            var key = (message, index ?? blockId ?? "0");
            if (kind == "tool_use")
            {
                if ((Scalar(raw, "id") ?? blockId) is { } id) toolInputs[id] = raw;
                yield break;
            }
            if (kind == "tool_result")
            {
                if ((Scalar(raw, "tool_use_id") ?? blockId) is { } id && ToolResults.Add(id))
                    foreach (var part in wire.Tool(ToolActivity(turn, id, toolInputs.GetValueOrDefault(id), raw))) yield return part;
                yield break;
            }
            if (kind is not ("content_block_start" or "content_block_stop" or "content_block_delta")) yield break;
            if (kind == "content_block_stop")
            {
                if (blocks.TryGetValue(key, out var closing)) foreach (var part in CloseBlock(closing)) yield return part;
                yield break;
            }
            var type = String(start, "type") ?? String(raw, "block_type") ?? String(delta, "type");
            if (type == "tool_use" && blockId is not null) toolInputs[blockId] = start;
            if (type is not ("text" or "text_delta" or "thinking" or "reasoning" or "thinking_delta" or "reasoning_delta" or "signature_delta")) yield break;
            var thinking = type is not ("text" or "text_delta");
            if (!thinking && turn.Structured) yield break;
            if (!blocks.TryGetValue(key, out var block))
            {
                block = new Block(thinking);
                blocks[key] = block;
            }
            if (block.Closed) yield break;
            var content = kind == "content_block_delta" ? delta : start.ValueKind == JsonValueKind.Object ? start : raw;
            if (type == "signature_delta") { block.Signature = String(content, "signature"); yield break; }
            if ((String(content, "text") ?? String(content, "thinking") ?? String(content, "reasoning")) is not { Length: > 0 } chunk) yield break;
            if (block.Index is null)
            {
                block.Index = wire.NextIndex;
                opened.Add(block);
                if (thinking) yield return wire.StartReasoning(block.Id);
                else foreach (var part in wire.StartText(block.Id)) yield return part;
            }
            block.Raw.Append(chunk);
            foreach (var part in Flush(block, false)) yield return part;
        }

        internal IEnumerable<ResponseStreamPart> Close()
        {
            foreach (var block in opened) foreach (var part in CloseBlock(block)) yield return part;
        }

        private IEnumerable<ResponseStreamPart> CloseBlock(Block block)
        {
            if (block.Closed || block.Index is not int index) yield break;
            block.Closed = true;
            foreach (var part in Flush(block, true)) yield return part;
            var value = block.Visible;
            (block.Thinking ? reasoning : text).Enqueue(value);
            if (block.Thinking)
                foreach (var part in wire.EndReasoning(index, value, block.Id,
                    block.Signature is { } signature ? new() { ["signature"] = Element(Visible(signature, turn)) } : null)) yield return part;
            else foreach (var part in wire.EndText(index, value, itemId: block.Id)) yield return part;
        }

        private IEnumerable<ResponseStreamPart> Flush(Block block, bool final)
        {
            var value = AgentWireMetadata.VisibleText(block.Raw.ToString(), turn.Key, final);
            if (value.Length <= block.Visible.Length) yield break;
            var delta = value[block.Visible.Length..];
            block.Visible = value;
            yield return block.Thinking ? wire.ReasoningDelta(block.Index!.Value, delta, block.Id) : wire.TextDelta(block.Index!.Value, delta, block.Id);
        }

        internal IEnumerable<ResponseStreamPart> PersistedText(string value)
        {
            var rest = TrimStreamed(text, Visible(value, turn));
            if (rest.Length > 0) foreach (var part in wire.Text(rest)) yield return part;
        }

        internal IEnumerable<ResponseStreamPart> PersistedReasoning(string value, JsonElement block)
        {
            var rest = TrimStreamed(reasoning, Visible(value, turn));
            if (rest.Length == 0) yield break;
            var index = wire.NextIndex;
            var id = "rs_" + Guid.NewGuid().ToString("N");
            yield return wire.StartReasoning(id);
            yield return wire.ReasoningDelta(index, rest, id);
            foreach (var part in wire.EndReasoning(index, rest, id, NativeMediaOptions.Metadata(M8tesProvider.Id, Safe(block, turn.Key)))) yield return part;
        }

        private static string TrimStreamed(Queue<string> queue, string value)
        {
            while (queue.TryPeek(out var prefix) && value.StartsWith(prefix, StringComparison.Ordinal))
            {
                queue.Dequeue();
                value = value[prefix.Length..];
            }
            return value;
        }

        private sealed class Block(bool thinking)
        {
            internal string Id { get; } = (thinking ? "rs_" : "msg_") + Guid.NewGuid().ToString("N");
            internal bool Thinking { get; } = thinking;
            internal StringBuilder Raw { get; } = new();
            internal string Visible { get; set; } = "";
            internal string? Signature { get; set; }
            internal bool Closed { get; set; }
            internal int? Index { get; set; }
        }
    }
}
