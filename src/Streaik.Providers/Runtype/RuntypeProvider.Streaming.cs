using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Runtype;

internal sealed partial class RuntypeProvider
{
    private sealed record Frame(string? SseId, string EventName, JsonElement Raw);
    private sealed record Track(int Index, string Id, StringBuilder Text);
    private sealed record ToolTrack(int Index, string Id, string Name, JsonElement Arguments);
    private sealed record MediaFile(string Url, string MediaType, string? Name, int Bytes);
    private const int MediaLimit = 20 * 1024 * 1024;

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var route = Parse(request.Model);
        var options = AgentWireMetadata.ScopedOptions(request, Id, NoReservedOptions);
        if (route.Operation != Operation.Events && (route.Operation != Operation.Execute || Detached(options, headers)))
        {
            var result = await CompleteAsync(request, route, options, headers, ct);
            foreach (var part in Buffered(result)) yield return part;
            yield break;
        }

        string? execution = null;
        string? after = null;
        HttpRequestMessage http;
        if (route.Operation == Operation.Events)
        {
            execution = RequireReference(request, route, options, "executionId");
            after = Option(options, "after");
            var query = new List<string>();
            if (after is not null) query.Add("after=" + Uri.EscapeDataString(after));
            if (Reference(request, route, options, "conversationId") is { } conversation)
                query.Add("conversationId=" + Uri.EscapeDataString(conversation));
            http = Request(HttpMethod.Get, route.AgentPath + $"/executions/{Uri.EscapeDataString(execution)}/events"
                + (query.Count == 0 ? "" : "?" + string.Join('&', query)), stream: true);
        }
        else http = ExecuteRequest(request, route, options, headers, true);

        using (http)
        using (var client = clients.CreateClient(Id))
        using (var upstream = await NativeHttp.SendAsync(client, http, ct))
        {
            if (upstream.StatusCode == HttpStatusCode.Accepted || upstream.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                foreach (var part in Buffered(Result(request.Model!, route, await ReadAsync(upstream, ct), ReceiptTool))) yield return part;
                yield break;
            }
            await foreach (var part in ReadEvents(request.Model!, route.Agent!, execution, after, upstream, ct)) yield return part;
        }
    }

    private static IEnumerable<ResponseStreamPart> Buffered(ResponseResult result)
    {
        var wire = new AgentResponses(result.Model!, Id, result.Id, result.CreatedAt);
        yield return wire.Created();
        var index = 0;
        foreach (var item in result.Output ?? [])
        {
            if (item is ResponseMcpCallItem tool)
            {
                foreach (var part in wire.Tool(tool)) yield return part;
                index++;
            }
            else if (item is ResponseInputMessage message && message.Content.Parts?.OfType<OutputTextPart>().FirstOrDefault() is { } text)
            {
                foreach (var part in wire.StartText(message.Id)) yield return part;
                yield return wire.TextDelta(index, text.Text, message.Id);
                foreach (var part in wire.EndText(index++, text.Text, itemId: message.Id)) yield return part;
            }
        }
        var progress = wire.InProgress();
        if (result.Status == "failed") yield return wire.Failed(result);
        else if (result.Status == "queued")
        {
            yield return new ResponseQueuedEvent { SequenceNumber = progress.SequenceNumber, Response = result };
            yield return wire.Incomplete(result);
        }
        else if (result.Status == "in_progress") yield return wire.Incomplete(result);
        else yield return new ResponseCompleted { SequenceNumber = progress.SequenceNumber, Response = result };
    }

    private async IAsyncEnumerable<ResponseStreamPart> ReadEvents(string model, string agent, string? execution, string? cursor,
        HttpResponseMessage upstream, [EnumeratorCancellation] CancellationToken ct)
    {
        var wire = new AgentResponses(model, Id);
        var events = new List<Frame>();
        var files = new List<MediaFile>();
        var eventBudget = 4 * 1024 * 1024; // Retain diagnostics in finish metadata without unbounded buffering on tails.
        var mediaBudget = MediaLimit;
        var eventsTruncated = false;
        var texts = new Dictionary<string, Track>(StringComparer.Ordinal);
        var reasoning = new Dictionary<string, Track>(StringComparer.Ordinal);
        var tools = new Dictionary<string, ToolTrack>(StringComparer.Ordinal);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        var terminal = false;
        var failed = false;
        var sawText = false;
        var identityEmitted = false;
        JsonElement last = JsonSerializer.SerializeToElement<object?>(null, Json);
        ResponseUsage? usage = null;
        yield return wire.Created();
        await using var stream = await upstream.Content.ReadAsStreamAsync(ct);
        await foreach (var item in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (item.Data == "[DONE]") break;
            if (string.IsNullOrWhiteSpace(item.Data)) continue;
            last = Safe(JsonSerializer.Deserialize<JsonElement>(item.Data, Json));
            cursor = item.EventId ?? cursor;
            var type = String(last, "type") ?? item.EventType;
            var frame = new Frame(item.EventId, item.EventType, last);
            if (!eventsTruncated && events.Count < 2048 && item.Data.Length <= eventBudget)
            {
                events.Add(frame);
                eventBudget -= item.Data.Length;
            }
            else
            {
                eventsTruncated = true;
                yield return wire.InProgress(frame);
            }
            execution = String(last, "executionId") ?? String(last, "agentExecutionId") ?? execution;
            usage = Usage(last) ?? usage;
            if (!identityEmitted && execution is not null)
            {
                identityEmitted = true;
                foreach (var part in wire.Tool(Identity(agent, last, execution))) yield return part;
            }
            var id = String(last, "id") ?? String(last, "partId") ?? "default";
            switch (type)
            {
                case "text_start":
                case "text_delta":
                case "text_complete":
                    if (!texts.TryGetValue(id, out var text))
                    {
                        text = texts[id] = new(wire.NextIndex, $"msg_{Guid.NewGuid():N}", new());
                        foreach (var part in wire.StartText(text.Id)) yield return part;
                    }
                    var delta = type == "text_delta" ? String(last, "delta") : type == "text_complete" && text.Text.Length == 0 ? String(last, "text") : null;
                    if (delta is { Length: > 0 })
                    {
                        sawText = true;
                        text.Text.Append(delta);
                        yield return wire.TextDelta(text.Index, delta, text.Id);
                    }
                    if (type == "text_complete")
                    {
                        foreach (var part in wire.EndText(text.Index, String(last, "text") ?? text.Text.ToString(), itemId: text.Id)) yield return part;
                        texts.Remove(id);
                    }
                    break;
                case "reasoning_start":
                case "reasoning_delta":
                case "reasoning_complete":
                    if (!reasoning.TryGetValue(id, out var thought))
                    {
                        thought = reasoning[id] = new(wire.NextIndex, $"rs_{Guid.NewGuid():N}", new());
                        yield return wire.StartReasoning(thought.Id);
                    }
                    var thoughtDelta = type == "reasoning_delta" ? String(last, "delta") : type == "reasoning_complete" && thought.Text.Length == 0 ? String(last, "text") : null;
                    if (thoughtDelta is { Length: > 0 })
                    {
                        thought.Text.Append(thoughtDelta);
                        yield return wire.ReasoningDelta(thought.Index, thoughtDelta, thought.Id);
                    }
                    if (type == "reasoning_complete")
                    {
                        foreach (var part in wire.EndReasoning(thought.Index, String(last, "text") ?? thought.Text.ToString(), thought.Id)) yield return part;
                        reasoning.Remove(id);
                    }
                    break;
                case "tool_start":
                case "tool_input_complete":
                case "tool_complete":
                    var toolId = String(last, "toolCallId") ?? id;
                    var arguments = Property(last, "parameters");
                    if (!tools.TryGetValue(toolId, out var tool))
                    {
                        var toolName = String(last, "toolName") ?? "runtype_tool";
                        if (toolName is "download_file" or "upload_files" or "generate_video" or "generate_speech" or ReceiptTool)
                            toolName = "runtype_" + toolName;
                        tool = tools[toolId] = new(wire.NextIndex, $"runtype-tool-{Guid.NewGuid():N}", toolName, arguments);
                        yield return wire.StartTool(new() { Id = tool.Id, Name = tool.Name, ServerLabel = Id, Status = "in_progress",
                            Arguments = arguments.ValueKind == JsonValueKind.Undefined ? "{}" : arguments.GetRawText() });
                    }
                    if (arguments.ValueKind != JsonValueKind.Undefined) tool = tools[toolId] = tool with { Arguments = arguments };
                    if (type == "tool_complete")
                    {
                        var result = Property(last, "result");
                        yield return wire.EndTool(tool.Index, AgentWireMetadata.Activity(Id, tool.Id, tool.Name,
                            result.ValueKind == JsonValueKind.Undefined ? last : result,
                            tool.Arguments.ValueKind == JsonValueKind.Undefined ? null : tool.Arguments,
                            failed: Property(last, "success").ValueKind == JsonValueKind.False));
                        tools.Remove(toolId);
                    }
                    break;
                case "source" when String(last, "url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0:
                    foreach (var part in wire.Text("", [new { type = "url_citation", url, title = String(last, "title") ?? url,
                        start_index = 0, end_index = 0 }])) yield return part;
                    break;
                case "media_complete":
                    if (mediaBudget > 0 && await ReadMedia(last, mediaBudget, ct) is { } file)
                    {
                        mediaBudget -= file.Bytes;
                        files.Add(file);
                    }
                    break;
                case "approval_start":
                    foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"runtype-activity-{Guid.NewGuid():N}", "runtype_" + type, last)))
                        yield return part;
                    break;
                case "execution_error":
                case "error" when Property(last, "recoverable").ValueKind != JsonValueKind.True:
                    failed = terminal = true;
                    break;
                case "execution_complete":
                    terminal = true;
                    failed = Property(last, "success").ValueKind == JsonValueKind.False || Failed(String(last, "status"));
                    break;
            }
            if (terminal) break;
        }

        foreach (var text in texts.Values)
            foreach (var part in wire.EndText(text.Index, text.Text.ToString(), itemId: text.Id)) yield return part;
        foreach (var thought in reasoning.Values)
            foreach (var part in wire.EndReasoning(thought.Index, thought.Text.ToString(), thought.Id)) yield return part;
        if (terminal && !sawText && ResultText(last) is { Length: > 0 } resultText)
            foreach (var part in wire.Text(resultText)) yield return part;

        var metadata = new { raw = last, executionId = execution, sseId = cursor, events, eventsTruncated,
            files = files.Select(file => new { file.Url, file.MediaType, file.Name }).ToArray(), httpStatus = (int)upstream.StatusCode, headers = responseHeaders };
        if (failed) yield return wire.Failed(metadata, String(last, "error") ?? String(Property(last, "error"), "message")
            ?? String(last, "stopReason") ?? "Runtype execution failed.", usage);
        else if (terminal) yield return wire.Finished(metadata, usage);
        else yield return wire.Incomplete(wire.Result("incomplete", metadata, usage));
    }

    private async Task<MediaFile?> ReadMedia(JsonElement frame, int limit, CancellationToken ct)
    {
        var url = String(frame, "url");
        var mediaType = MediaTypeHeaderValue.TryParse(String(frame, "mediaType"), out var advertised) ? advertised.MediaType! : "application/octet-stream";
        var name = String(frame, "filename") ?? String(frame, "name");
        try
        {
            if (url?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) != true && url is not null)
            {
                using var client = clients.CreateClient(Assets);
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(client, url, mediaType, limit, ct);
                return data.Length == 0 ? null : new($"data:{mime};base64,{data}", mime, name, Base64Length(data));
            }
            var encoded = url ?? String(frame, "data");
            if (string.IsNullOrEmpty(encoded) || encoded.Length > ((limit + 2) / 3) * 4 + 128) return null;
            var file = url is not null ? EmbeddedAttachment.FromDataUrl(encoded, name) : EmbeddedAttachment.FromBase64(encoded, mediaType, name);
            return file.Bytes.Length is > 0 && file.Bytes.Length <= limit
                ? new($"data:{file.MediaType};base64,{Convert.ToBase64String(file.Bytes)}", file.MediaType, name, file.Bytes.Length) : null;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ProviderRequestException)
        {
            // The native event still appears in metadata, even if its asset cannot be inlined.
            return null;
        }

        static int Base64Length(string value) => value.Length / 4 * 3 - (value.EndsWith("==", StringComparison.Ordinal) ? 2 : value.EndsWith('=') ? 1 : 0);
    }
}
