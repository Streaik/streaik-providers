using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

// Helpers for providers that expose a single agent turn through the Responses wire contract.
internal sealed class AgentResponses(string model, string provider, string? responseId = null, long? createdAt = null, string? messageId = null)
{
    private readonly string id = responseId ?? $"resp_{Guid.NewGuid():N}";
    private readonly long created = createdAt ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private string TextId => messageId ?? id + "_message";
    private string ReasoningId => id + "_reasoning";
    private readonly List<object> output = [];
    private int sequence;

    internal static string? LatestText(ResponseRequest request)
    {
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } value ? value.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("none" or "auto"))
            throw new ProviderRequestException("This agent executes its configured tools, not client tools.", 422);
        if (request.Input?.Items?.LastOrDefault() is { } last)
        {
            if (last is not ResponseInputMessage { Role: ResponseRole.User } message)
                throw new ProviderRequestException("This agent requires a new user turn.");
            return message.Content.Text ?? string.Join('\n', (message.Content.Parts ?? []).Select(part => part is InputTextPart text
                ? text.Text : throw new ProviderRequestException("This agent accepts only text input.", 422)));
        }
        return request.Input?.Text;
    }

    internal static Dictionary<string, JsonElement> Options(ResponseRequest request, string provider)
        => NativeMediaOptions.Read(provider, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "stream", "agent" });

    internal ResponseCreated Created() => new() { SequenceNumber = sequence++, Response = Result("in_progress") };

    internal ResponseInProgress InProgress(object? metadata = null, bool includeOutput = true)
        => new() { SequenceNumber = sequence++, Response = Result("in_progress", metadata, includeOutput: includeOutput) };

    internal ResponseResult Complete(object metadata, ResponseUsage? usage = null) => Result("completed", metadata, usage);

    internal ResponseCompleted Finished(object metadata, ResponseUsage? usage = null)
        => new() { SequenceNumber = sequence++, Response = Complete(metadata, usage) };

    internal ResponseCompleted Finished(ResponseResult result) => new() { SequenceNumber = sequence++, Response = result };

    internal ResponseFailed Failed(ResponseResult result) => new() { SequenceNumber = sequence++, Response = result };

    internal ResponseFailed Failed(object metadata, string message, ResponseUsage? usage = null)
    {
        var result = Result("failed", metadata, usage);
        result.Error = new() { Code = $"{provider}_turn_failed", Message = message };
        return Failed(result);
    }

    internal ResponseResult Result(string status, object? metadata = null, ResponseUsage? usage = null, bool includeOutput = true) => new()
    {
        Id = id, Model = model, Status = status, CreatedAt = created, Usage = usage,
        CompletedAt = status == "completed" ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : null,
        Output = includeOutput ? [.. output] : [], AdditionalProperties = metadata is null ? null : new()
        { ["providerMetadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [provider] = metadata }, MediaHttp.Json) }
    };

    internal void Add(object item) => output.Add(item);

    internal ResponseInputMessage Message(string text, object[]? annotations = null, string? itemId = null) => new()
    {
        Id = itemId ?? TextId, Role = ResponseRole.Assistant, Status = "completed",
        Content = new ResponseMessageContent([new OutputTextPart(text) { Annotations = annotations ?? [] }])
    };

    internal IEnumerable<ResponseStreamPart> StartText(string? itemId = null, bool refusal = false)
    {
        var item = refusal ? Refusal("", itemId!) : Message("", itemId: itemId);
        var index = output.Count;
        output.Add(item);
        yield return new ResponseOutputItemAdded { SequenceNumber = sequence++, OutputIndex = index,
            Item = new() { Id = item.Id, Role = "assistant", Type = "message", Status = "in_progress" } };
        yield return new ResponseContentPartAdded { SequenceNumber = sequence++, OutputIndex = index, ItemId = item.Id!, ContentIndex = 0,
            Part = refusal ? RefusalPart("") : WirePart("") };
    }

    internal ResponseOutputTextDelta TextDelta(int index, string delta, string? itemId = null) => new()
    { SequenceNumber = sequence++, Outputindex = index, ItemId = itemId ?? TextId, ContentIndex = 0, Delta = delta };

    internal int NextIndex => output.Count;

    internal static ResponseInputMessage Refusal(string text, string itemId) => new()
    {
        Id = itemId, Role = ResponseRole.Assistant, Status = "completed",
        Content = new ResponseMessageContent([new RefusalContentPart { Refusal = text }])
    };

    internal ResponseRefusalDelta RefusalDelta(int index, string delta, string itemId) => new()
    { SequenceNumber = sequence++, OutputIndex = index, ItemId = itemId, ContentIndex = 0, Delta = delta };

    internal IEnumerable<ResponseStreamPart> EndRefusal(int index, string text, string itemId)
    {
        var item = Refusal(text, itemId);
        output[index] = item;
        yield return new ResponseRefusalDone { SequenceNumber = sequence++, OutputIndex = index, ItemId = itemId, ContentIndex = 0, Refusal = text };
        yield return new ResponseContentPartDone { SequenceNumber = sequence++, OutputIndex = index, ItemId = itemId, ContentIndex = 0, Part = RefusalPart(text) };
        yield return new ResponseOutputItemDone { SequenceNumber = sequence++, OutputIndex = index, Item = WireItem(item) };
    }

    internal IEnumerable<ResponseStreamPart> EndText(int index, string text, object[]? annotations = null, string? itemId = null)
    {
        var item = Message(text, annotations, itemId);
        output[index] = item;
        yield return new ResponseOutputTextDone { SequenceNumber = sequence++, Outputindex = index, ItemId = item.Id!, ContentIndex = 0, Text = text };
        yield return new ResponseContentPartDone { SequenceNumber = sequence++, OutputIndex = index, ItemId = item.Id!, ContentIndex = 0, Part = WirePart(text, annotations) };
        yield return new ResponseOutputItemDone { SequenceNumber = sequence++, OutputIndex = index, Item = WireItem(item) };
    }

    internal ResponseIncompleteEvent Incomplete(ResponseResult result) => new() { SequenceNumber = sequence++, Response = result };

    internal ResponseOutputItemAdded StartReasoning(string? itemId = null)
    {
        var item = new ResponseReasoningItem { Id = itemId ?? ReasoningId, Status = "in_progress" };
        var index = output.Count;
        output.Add(item);
        return new() { SequenceNumber = sequence++, OutputIndex = index, Item = WireItem(item) };
    }

    internal ResponseReasoningSummaryTextDelta ReasoningDelta(int index, string delta, string? itemId = null) => new()
    { SequenceNumber = sequence++, OutputIndex = index, ItemId = itemId ?? ReasoningId, SummaryIndex = 0, Delta = delta };

    internal IEnumerable<ResponseStreamPart> EndReasoning(int index, string text, string? itemId = null,
        Dictionary<string, JsonElement>? additionalProperties = null)
    {
        var item = new ResponseReasoningItem { Id = itemId ?? ReasoningId, Status = "completed", Summary = [new() { Text = text }],
            AdditionalProperties = additionalProperties };
        output[index] = item;
        yield return new ResponseReasoningSummaryTextDone { SequenceNumber = sequence++, OutputIndex = index, ItemId = item.Id, SummaryIndex = 0, Text = text };
        yield return new ResponseOutputItemDone { SequenceNumber = sequence++, OutputIndex = index, Item = WireItem(item) };
    }

    internal ResponseOutputItemAdded StartTool(ResponseMcpCallItem item)
    {
        var index = output.Count;
        output.Add(item);
        return new() { SequenceNumber = sequence++, OutputIndex = index, Item = WireItem(item) };
    }

    internal ResponseOutputItemDone EndTool(int index, ResponseMcpCallItem item)
    {
        output[index] = item;
        return new() { SequenceNumber = sequence++, OutputIndex = index, Item = WireItem(item) };
    }

    internal IEnumerable<ResponseStreamPart> Text(string text, object[]? annotations = null)
    {
        var index = NextIndex;
        var itemId = $"{TextId}_{index}";
        foreach (var part in StartText(itemId)) yield return part;
        yield return TextDelta(index, text, itemId);
        foreach (var part in EndText(index, text, annotations, itemId)) yield return part;
    }

    internal IEnumerable<ResponseStreamPart> Tool(ResponseMcpCallItem item)
    {
        var index = NextIndex;
        yield return StartTool(new() { Id = item.Id, Name = item.Name, ServerLabel = item.ServerLabel,
            Arguments = item.Arguments, Status = "in_progress" });
        yield return EndTool(index, item);
    }

    internal IEnumerable<ResponseStreamPart> Function(ResponseFunctionCallItem item)
    {
        var index = NextIndex;
        yield return StartFunction(item);
        yield return EndFunction(index, item);
    }

    internal ResponseOutputItemAdded StartFunction(ResponseFunctionCallItem item)
    {
        var pending = new ResponseFunctionCallItem { Id = item.Id, CallId = item.CallId, Name = item.Name, Arguments = "", Status = "in_progress" };
        var index = NextIndex;
        output.Add(pending);
        return new() { SequenceNumber = sequence++, OutputIndex = index, Item = WireItem(pending) };
    }

    internal ResponseFunctionCallArgumentsDelta FunctionDelta(int index, string delta, string itemId) => new()
    { SequenceNumber = sequence++, OutputIndex = index, ItemId = itemId, Delta = delta };

    internal ResponseFunctionCallArgumentsDone FunctionDone(int index, string arguments, string itemId) => new()
    { SequenceNumber = sequence++, OutputIndex = index, ItemId = itemId, Arguments = arguments };

    internal ResponseOutputItemDone EndFunction(int index, ResponseFunctionCallItem item)
    {
        output[index] = item;
        return new() { SequenceNumber = sequence++, OutputIndex = index, Item = WireItem(item) };
    }

    internal void DiscardLast() => output.RemoveAt(output.Count - 1);

    internal IEnumerable<ResponseStreamPart> Approval(ResponseMcpApprovalRequestItem item)
    {
        var index = NextIndex;
        output.Add(item);
        yield return new ResponseOutputItemAdded { SequenceNumber = sequence++, OutputIndex = index, Item = WireItem(item) };
        yield return new ResponseOutputItemDone { SequenceNumber = sequence++, OutputIndex = index, Item = WireItem(item) };
    }

    private static ResponseStreamItem WireItem(ResponseInputItem item)
        => JsonSerializer.SerializeToElement(item, ResponseJson.Default).Deserialize<ResponseStreamItem>(ResponseJson.Default)!;

    private static ResponseStreamContentPart WirePart(string text, object[]? annotations = null)
        => JsonSerializer.SerializeToElement<ResponseContentPart>(new OutputTextPart(text) { Annotations = annotations ?? [] }, ResponseJson.Default)
            .Deserialize<ResponseStreamContentPart>(ResponseJson.Default)!;

    private static ResponseStreamContentPart RefusalPart(string text)
        => JsonSerializer.SerializeToElement<ResponseContentPart>(new RefusalContentPart { Refusal = text }, ResponseJson.Default)
            .Deserialize<ResponseStreamContentPart>(ResponseJson.Default)!;
}
