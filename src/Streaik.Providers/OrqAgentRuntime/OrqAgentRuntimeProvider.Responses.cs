using System.Runtime.CompilerServices;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OrqAgentRuntime;

public sealed partial class OrqAgentRuntimeProvider
{
    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in ResponseParts(request, false, headers, ct))
        {
            if (part is ResponseFailed { Response: { } failed })
                throw new ProviderRequestException(failed.Error?.Message ?? "Orq deployment invocation failed.", 502);
            if (part is ResponseCompleted { Response: { } completed }) return completed;
            if (part is ResponseIncompleteEvent { Response: { } incomplete }) return incomplete;
        }
        throw new IOException("Orq returned no response.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ResponseParts(request, true, headers, ct);

    private async IAsyncEnumerable<ResponseStreamPart> ResponseParts(ResponseRequest request, bool stream,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        Frame? latest = null;
        AgentResponses? response = null;
        var texts = new Dictionary<int, (int Index, string Id)>();
        var reasoning = new Dictionary<int, (int Index, string Id)>();
        var tools = new Dictionary<(int Choice, int Tool), (int Index, ResponseFunctionCallItem Item)>();
        var model = request.Model!;
        await foreach (var frame in InvokeAsync(InvokeBody(request, stream), stream, headers, ct))
        {
            latest = frame;
            if (response is null)
            {
                response = new AgentResponses(model, Id, frame.Turn.Id, frame.Turn.Created);
                var created = response.Created();
                DescribeRequest(created.Response!, request);
                yield return created;
                var progress = response.InProgress();
                DescribeRequest(progress.Response!, request);
                yield return progress;
            }
            foreach (var choice in frame.Choices)
            {
                if (choice.Reasoning is not null || choice.State.Signature is not null || choice.State.Redacted is not null)
                {
                    if (!reasoning.TryGetValue(choice.Index, out var item))
                    {
                        reasoning[choice.Index] = item = (response.NextIndex, $"rs_{frame.Turn.Id}_{choice.Index}");
                        yield return response.StartReasoning(item.Id);
                    }
                    if (choice.Reasoning is { } delta) yield return response.ReasoningDelta(item.Index, delta, item.Id);
                }
                if (choice.Text is { } text)
                {
                    if (!texts.TryGetValue(choice.Index, out var item))
                    {
                        texts[choice.Index] = item = (response.NextIndex, $"msg_{frame.Turn.Id}_{choice.Index}");
                        foreach (var start in response.StartText(item.Id)) yield return start;
                    }
                    yield return response.TextDelta(item.Index, text, item.Id);
                }
                foreach (var tool in choice.Tools)
                {
                    var key = (choice.Index, tool.Index);
                    var delta = tool.Arguments;
                    if (!tools.TryGetValue(key, out var item))
                    {
                        if (tool.State.Name is not { Length: > 0 } name) continue;
                        tools[key] = item = (response.NextIndex, new ResponseFunctionCallItem
                        { Id = $"fc_{frame.Turn.Id}_{choice.Index}_{tool.Index}", CallId = tool.State.Id, Name = name, Status = "in_progress" });
                        yield return response.StartFunction(item.Item);
                        delta = tool.State.Arguments == "{}" && tool.Arguments is null ? null : tool.State.Arguments;
                    }
                    if (delta is not null) yield return response.FunctionDelta(item.Index, delta, item.Item.Id!);
                }
            }
        }

        if (response is null || latest is null) throw new IOException("Orq returned an empty stream.");
        var turn = latest.Turn;
        var raw = turn.Summary;
        var metadata = Metadata(model, raw);
        var usage = ResponsesUsage(turn.Usage);
        if (latest.Error is { } error)
        {
            var failure = response.Failed(metadata, error, usage);
            DescribeRequest(failure.Response!, request);
            yield return failure;
            yield break;
        }

        var annotations = Citations(raw);
        foreach (var (index, choice) in turn.Choices)
        {
            if (reasoning.TryGetValue(index, out var thought))
            {
                var replay = new Dictionary<string, System.Text.Json.JsonElement> { [Id] = Element(new
                { deploymentKey = model, reasoning = choice.Reasoning, reasoning_signature = choice.Signature, redacted_reasoning = choice.Redacted }) };
                foreach (var part in response.EndReasoning(thought.Index, choice.Reasoning, thought.Id, replay)) yield return part;
            }
            if (texts.TryGetValue(index, out var text))
                foreach (var part in response.EndText(text.Index, choice.Text, annotations, text.Id)) yield return part;
            foreach (var (toolIndex, tool) in choice.Tools)
                if (tools.TryGetValue((index, toolIndex), out var entry))
                {
                    entry.Item.Arguments = tool.Arguments;
                    entry.Item.Status = "completed";
                    yield return response.FunctionDone(entry.Index, tool.Arguments, entry.Item.Id!);
                    yield return response.EndFunction(entry.Index, entry.Item);
                }
        }

        var reason = turn.Choices.Select(pair => pair.Value.Finish).FirstOrDefault(finish => finish is "length" or "content_filter");
        var result = response.Result(reason is null ? "completed" : "incomplete", metadata, usage);
        result.CompletedAt = Timestamp(raw, "finalized") ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        DescribeRequest(result, request);
        if (reason is null) yield return response.Finished(result);
        else
        {
            result.IncompleteDetails = Element(new { reason = reason == "length" ? "max_output_tokens" : reason });
            yield return response.Incomplete(result);
        }
    }

    private static void DescribeRequest(ResponseResult result, ResponseRequest request)
    {
        result.Metadata = request.Metadata;
        result.Temperature = request.Temperature;
        result.Tools = request.Tools?.Cast<object>() ?? [];
        result.ToolChoice = request.ToolChoice;
        result.ParallelToolCalls = request.ParallelToolCalls;
        result.Text = request.Text;
        result.MaxOutputTokens = request.MaxOutputTokens;
        result.Store = request.Store;
    }
}
