using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ZaiProvider
{
    private enum AgentEventKind { Frame, Text, Reasoning, ToolStart, ToolProgress, ToolResult, File }
    private sealed record AgentEvent(AgentEventKind Kind, string? Text = null, string? CallId = null, string? Name = null,
        object? Value = null, FileUIPart? File = null);

    // Z.AI agent bookkeeping is per request; in particular HTML deltas must never share state across turns.
    private sealed class AgentTurn(string agent, string key)
    {
        public string TraceId { get; } = "zai-" + Guid.NewGuid().ToString("N");
        public string? UpstreamId { get; set; }
        public string? ConversationId { get; set; }
        public string? AsyncId { get; set; }
        public JsonElement Raw { get; set; }
        public ChatCompletionUsage? Usage { get; set; }
        public string? Reason { get; set; }
        public string? Error { get; set; }
        public string Agent { get; } = agent;
        public string Key { get; } = key;
        public string FinishReason => Error is not null ? "error" : Reason is null or "tool_calls" ? "stop" : Reason;
        public JsonElement Metadata(object? activity = null, object? output = null) => JsonSerializer.SerializeToElement(
            new { agent_id = Agent, conversation_id = ConversationId, async_id = AsyncId, raw = Raw.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : Raw,
                activity, output }, Json);
        public Dictionary<string, JsonElement> Scoped(object? activity = null, object? output = null) => new() { [Id] = Metadata(activity, output) };
        public Dictionary<string, JsonElement> ChatMetadata(object? activity = null, object? output = null)
            => new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Scoped(activity, output), Json) };
        public Dictionary<string, Dictionary<string, object>?> UiMetadata() => new()
            { [Id] = Metadata().Deserialize<Dictionary<string, object>>(Json) };
    }

    private sealed class SlideTool(string id, string name)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string? NativeId { get; set; }
        public string? Position { get; set; }
        public StringBuilder Input { get; } = new();
        public StringBuilder Output { get; } = new();
        public JsonElement Last { get; set; }
    }

    private async IAsyncEnumerable<AgentEvent> ObserveAgentAsync(AgentTurn turn, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        SlideTool? tool = null;
        var ordinal = 0;
        var assetBytes = 0L;
        var downloaded = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var raw in ReadAgentAsync(turn.Agent, payload, headers, turn.Key, stream, ct))
        {
            turn.UpstreamId ??= String(raw, "id") ?? String(raw, "async_id");
            turn.AsyncId ??= String(raw, "async_id");
            turn.ConversationId = String(raw, "conversation_id") ?? turn.ConversationId;
            var urls = (turn.Agent == Vidu ? AgentContent(raw) : []).Where(part => String(part.Content, "type") == "video_url")
                .Select(part => String(part.Content, "video_url")).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            turn.Raw = NativeMediaOptions.SafeResult(raw, turn.Key);
            foreach (var url in urls) turn.Raw = NativeMediaOptions.SafeResult(turn.Raw, turn.Key, url);
            if (Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage) turn.Usage = usage.Deserialize<ChatCompletionUsage>(Json);
            turn.Reason = Finish(raw) ?? turn.Reason;
            turn.Error = ErrorMessage(raw, turn.Key) ?? (turn.Reason is "sensitive" or "network_error" ? "Z.AI could not complete the agent request." : null);
            yield return new(AgentEventKind.Frame);
            if (turn.Error is not null) break;

            foreach (var (phase, part) in AgentContent(turn.Raw))
            {
                if (turn.Agent == Slides && Property(part, "object") is { ValueKind: JsonValueKind.Object } operation)
                {
                    var name = String(operation, "tool_name") ?? tool?.Name ?? "zai_slide_tool";
                    var nativeId = String(operation, "tool_call_id") ?? String(operation, "id");
                    var position = Property(operation, "position") is { ValueKind: JsonValueKind.Array } pos ? pos.GetRawText() : null;
                    if (tool is not null && (name != tool.Name || Conflict(tool.NativeId, nativeId) || Conflict(tool.Position, position)))
                    {
                        foreach (var completed in CompleteSlideTool(tool)) yield return completed;
                        tool = null;
                    }
                    var started = tool is null;
                    tool ??= new SlideTool(turn.TraceId + "-slide-" + ++ordinal, name);
                    tool.NativeId ??= nativeId;
                    tool.Position ??= position;
                    AppendFragment(tool.Input, Property(operation, "input"));
                    AppendFragment(tool.Output, Property(operation, "output"));
                    tool.Last = operation;
                    if (started) yield return new(AgentEventKind.ToolStart, CallId: tool.Id, Name: tool.Name, Value: ToolInput(tool));
                    yield return new(AgentEventKind.ToolProgress, CallId: tool.Id, Name: tool.Name,
                        Value: ToolResult(tool.Last, "Slide tool is running."));
                    // In batch results each object is a complete tool operation, even when adjacent tools share a name.
                    if (!stream)
                    {
                        foreach (var completed in CompleteSlideTool(tool)) yield return completed;
                        tool = null;
                    }
                    continue;
                }

                var text = part.ValueKind == JsonValueKind.String ? part.GetString() : String(part, "text");
                if (string.IsNullOrEmpty(text) || phase == "tool") continue;
                if (tool is not null)
                {
                    foreach (var completed in CompleteSlideTool(tool)) yield return completed;
                    tool = null;
                }
                yield return new(phase == "thinking" ? AgentEventKind.Reasoning : AgentEventKind.Text, text);
            }

            if (turn.Agent == Vidu && String(raw, "status") == "success")
            {
                if (urls.Length is 0 or > 4) throw new JsonException("Z.AI returned an unexpected number of videos.");
                foreach (var url in urls.Where(downloaded.Add))
                {
                    var file = await DownloadAgentVideoAsync(url, downloaded.Count, ct);
                    assetBytes += file.Url.Length * 3L / 4;
                    if (assetBytes > AssetLimit + 64) throw new ProviderRequestException("Z.AI videos exceed the inline size limit.", 413);
                    yield return new(AgentEventKind.File, File: file);
                }
                yield return new(AgentEventKind.Text, "Special effects video generated.");
            }
        }
        if (tool is not null)
            foreach (var completed in CompleteSlideTool(tool, turn.Error is not null)) yield return completed;
        if (turn.Raw.ValueKind == JsonValueKind.Undefined) throw new JsonException("Z.AI returned no agent events.");
    }

    private static bool Conflict(string? first, string? second) => first is not null && second is not null && first != second;

    private static void AppendFragment(StringBuilder buffer, JsonElement part)
    {
        var text = part.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => null,
            JsonValueKind.String => part.GetString(),
            _ => part.GetRawText()
        };
        if (string.IsNullOrEmpty(text)) return;
        const int maxToolChars = 2 * 1024 * 1024;
        // Some Z.AI tool events report full snapshots instead of deltas.
        if (buffer.Length > 0 && text.Length > buffer.Length && text.StartsWith(buffer.ToString(), StringComparison.Ordinal)) buffer.Clear();
        if (buffer.Length + text.Length > maxToolChars) throw new ProviderRequestException("Z.AI slide tool output exceeds the inline size limit.", 413);
        buffer.Append(text);
    }

    private static object ToolInput(SlideTool tool)
    {
        var input = tool.Input.ToString();
        try { if (input.Length > 0) return JsonSerializer.Deserialize<JsonElement>(input); }
        catch (JsonException) { }
        return new { input, position = Property(tool.Last, "position") is { ValueKind: JsonValueKind.Array } position ? (JsonElement?)position : null };
    }

    private static IEnumerable<AgentEvent> CompleteSlideTool(SlideTool tool, bool failed = false)
    {
        var output = tool.Output.ToString();
        var html = output.Length > 0 && (tool.Name is "add_slide" or "insert_page" || output.Contains("<html", StringComparison.OrdinalIgnoreCase));
        var file = html && !failed ? new FileUIPart { Filename = tool.Id + ".html", MediaType = "text/html",
            Url = "data:text/html;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(output)) } : null;
        object result = file is null
            ? ToolResult(new { input = ToolInput(tool), output, raw = tool.Last }, output.Length == 0 ? "Slide tool finished." : output, failed)
            : new { isError = false, content = new[] { new { type = "resource", resource = new { uri = $"zai://slides/{file.Filename}", mimeType = file.MediaType, text = output } } },
                structuredContent = new { input = ToolInput(tool), filename = file.Filename, raw = tool.Last } };
        yield return new(AgentEventKind.ToolResult, CallId: tool.Id, Name: tool.Name, Value: result);
        if (file is not null) yield return new(AgentEventKind.File, File: file);
    }

    private static object ToolResult(object structuredContent, string text, bool failed = false)
        => new { isError = failed, content = new[] { new { type = "text", text } }, structuredContent };

    private static object Activity(AgentEvent part) => new
    {
        type = part.Kind switch { AgentEventKind.ToolStart => "tool-input-available", AgentEventKind.ToolProgress or AgentEventKind.ToolResult => "tool-output-available", _ => "file" },
        toolCallId = part.CallId, toolName = part.Name, providerExecuted = part.Kind != AgentEventKind.File,
        preliminary = part.Kind == AgentEventKind.ToolProgress, input = part.Kind == AgentEventKind.ToolStart ? part.Value : null,
        output = part.Kind is AgentEventKind.ToolProgress or AgentEventKind.ToolResult ? part.Value : null, file = part.File
    };

    private async Task<ChatCompletion> CompleteAgentAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = AgentPayload(request, stream: false);
        var turn = new AgentTurn(request.Model[AgentPrefix.Length..], ApiKey());
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var outputs = new List<object>();
        await foreach (var part in ObserveAgentAsync(turn, payload, headers, false, ct))
        {
            if (part.Kind == AgentEventKind.Text) text.Append(part.Text);
            else if (part.Kind == AgentEventKind.Reasoning) reasoning.Append(part.Text);
            else if (part.Kind is AgentEventKind.ToolStart or AgentEventKind.ToolResult or AgentEventKind.File) outputs.Add(Activity(part));
        }
        if (turn.Error is { } error) throw ZaiUpstreamError(error);
        return new() { Id = turn.UpstreamId ?? turn.TraceId, Model = request.Model, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Usage = turn.Usage,
            Choices = [new() { Index = 0, FinishReason = turn.FinishReason, Message = new() { Role = "assistant", Content = text.ToString(),
                AdditionalProperties = Reasoning(reasoning.ToString()) } }], AdditionalProperties = turn.ChatMetadata(output: outputs) };
    }

    private async IAsyncEnumerable<ChatCompletionUpdate> StreamAgentChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var payload = AgentPayload(request, stream: true);
        var turn = new AgentTurn(request.Model[AgentPrefix.Length..], ApiKey());
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string? completionId = null;
        var first = true;
        var outputs = new List<object>();
        await foreach (var part in ObserveAgentAsync(turn, payload, headers, true, ct))
        {
            completionId ??= turn.UpstreamId ?? turn.TraceId;
            var activity = part.Kind is AgentEventKind.ToolStart or AgentEventKind.ToolProgress or AgentEventKind.ToolResult or AgentEventKind.File ? Activity(part) : null;
            if (activity is not null && part.Kind != AgentEventKind.ToolProgress) outputs.Add(activity);
            yield return new() { Id = completionId, Model = request.Model, Created = created,
                Choices = [new() { Index = 0, Delta = new() { Role = first ? "assistant" : null,
                    Content = part.Kind == AgentEventKind.Text ? part.Text : null,
                    AdditionalProperties = part.Kind == AgentEventKind.Reasoning ? Reasoning(part.Text) : null } }],
                AdditionalProperties = turn.ChatMetadata(activity) };
            first = false;
        }
        if (turn.Error is { } error) throw ZaiUpstreamError(error);
        yield return new() { Id = completionId ?? turn.TraceId, Model = request.Model, Created = created, Usage = turn.Usage,
            Choices = [new() { Index = 0, FinishReason = turn.FinishReason }], AdditionalProperties = turn.ChatMetadata(output: outputs) };
    }

    private static Dictionary<string, JsonElement>? Reasoning(string? text) => string.IsNullOrEmpty(text) ? null
        : new() { ["reasoning_content"] = JsonSerializer.SerializeToElement(text) };

    internal async IAsyncEnumerable<UIMessagePart> StreamVercelAgentAsync(ChatRequest request, string model,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Tools?.Count > 0 || request.ToolChoice is not (null or "none" or "auto")) throw UnsupportedAgentTools();
        var options = request.ProviderMetadata?.TryGetValue(Id, out var native) == true
            ? new Dictionary<string, JsonElement> { [Id] = JsonSerializer.SerializeToElement(native, Json) } : null;
        var agent = model[AgentPrefix.Length..];
        var messages = (request.Messages ?? []).Where(message => message.Role == Role.user)
            .Select(message => JsonSerializer.SerializeToElement(message.Parts.Select(part => part switch
            {
                TextUIPart text => (object)new { type = "text", text = text.Text },
                FileUIPart file when file.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && file.ProviderReference is not { Count: > 0 }
                    => new { type = "image_url", image_url = file.Url },
                _ => new { type = "unsupported" }
            }), Json));
        var payload = AgentPayload(agent, messages, options, stream: true);
        var turn = new AgentTurn(agent, ApiKey());
        var callId = turn.TraceId + "-agent";
        var display = Agents.First(entry => entry.Id == agent).Name;
        var inputs = payload.Where(field => field.Key != "messages").ToDictionary();
        yield return new ToolCallPart { ToolCallId = callId, ToolName = "zai_" + agent, Title = display, Dynamic = true,
            ProviderExecuted = true, Input = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(inputs, Json), turn.Key) };

        var textId = turn.TraceId + "-text";
        var reasonId = turn.TraceId + "-reasoning";
        var textStarted = false;
        var reasoningStarted = false;
        var files = new List<object>();
        await foreach (var part in ObserveAgentAsync(turn, payload, headers, true, ct))
        {
            switch (part.Kind)
            {
                case AgentEventKind.Frame:
                    if (agent == Vidu && String(turn.Raw, "status") == "pending")
                        yield return new ToolOutputAvailablePart { ToolCallId = callId, Dynamic = true, ProviderExecuted = true, Preliminary = true,
                            Output = ToolResult(turn.Raw, "Video generation is pending."), ProviderMetadata = turn.UiMetadata() };
                    break;
                case AgentEventKind.ToolStart:
                    yield return new ToolCallPart { ToolCallId = part.CallId!, ToolName = part.Name!, Dynamic = true, ProviderExecuted = true,
                        Input = part.Value ?? new { }, ProviderMetadata = turn.UiMetadata() };
                    break;
                case AgentEventKind.ToolProgress:
                case AgentEventKind.ToolResult:
                    yield return new ToolOutputAvailablePart { ToolCallId = part.CallId!, Dynamic = true, ProviderExecuted = true,
                        Preliminary = part.Kind == AgentEventKind.ToolProgress, Output = part.Value!, ProviderMetadata = turn.UiMetadata() };
                    break;
                case AgentEventKind.File:
                    var file = part.File!;
                    files.Add(new { file.Filename, file.MediaType });
                    yield return file;
                    break;
                case AgentEventKind.Text:
                    if (!textStarted) { textStarted = true; yield return new TextStartUIMessageStreamPart { Id = textId }; }
                    yield return new TextDeltaUIMessageStreamPart { Id = textId, Delta = part.Text! };
                    break;
                case AgentEventKind.Reasoning:
                    if (!reasoningStarted) { reasoningStarted = true; yield return new ReasoningStartUIPart { Id = reasonId }; }
                    yield return new ReasoningDeltaUIPart { Id = reasonId, Delta = part.Text! };
                    break;
            }
        }
        if (reasoningStarted) yield return new ReasoningEndUIPart { Id = reasonId };
        if (textStarted) yield return new TextEndUIMessageStreamPart { Id = textId };
        yield return new ToolOutputAvailablePart { ToolCallId = callId, Dynamic = true, ProviderExecuted = true,
            Output = ToolResult(new { result = turn.Metadata(), files }, turn.Error ?? "Z.AI agent finished.", turn.Error is not null), ProviderMetadata = turn.UiMetadata() };
        if (turn.Error is { } error) yield return new ErrorUIPart { ErrorText = error };
        yield return new FinishUIPart { FinishReason = turn.FinishReason, MessageMetadata = new() { Model = request.Model, Timestamp = DateTimeOffset.UtcNow,
            Usage = new() { PromptTokens = turn.Usage?.PromptTokens, CompletionTokens = turn.Usage?.CompletionTokens, TotalTokens = turn.Usage?.TotalTokens },
            ProviderMetadata = turn.Scoped() } };
    }
}
