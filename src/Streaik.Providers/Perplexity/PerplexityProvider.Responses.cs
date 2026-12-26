using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class PerplexityProvider
{
    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (IsOperation(request.Model))
        {
            await foreach (var part in OperationAsync(request, headers, false, ct))
                if (part is ResponseCompleted { Response: { } response }) return response;
            throw new IOException("Perplexity returned no operation result.");
        }
        var (path, body) = ResponseBody(request, false);
        var raw = NormalizeResponse(await SendAsync(path, body, headers, ct), path == AgentPath);
        var result = Read<ResponseResult>(raw, ResponseJson.Default);
        if (path == AgentPath && result.Status is "completed" or "incomplete")
            await foreach (var file in AgentFilesAsync(raw, headers, ct)) result.Output = [.. result.Output ?? [], file];
        return result;
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (IsOperation(request.Model))
        {
            await foreach (var part in OperationAsync(request, headers, true, ct)) yield return part;
            yield break;
        }

        var (path, body) = ResponseBody(request, true);
        JsonElement lastResponse = default;
        JsonElement error = default;
        await foreach (var (name, data) in FramesAsync(path, body, headers, ct))
        {
            var frame = Frame(data);
            var type = String(frame, "type") ?? name;
            if (type == "error") { error = frame; continue; }
            var rawResponse = Property(frame, "response");
            if (rawResponse.ValueKind == JsonValueKind.Object)
            {
                lastResponse = NormalizeResponse(rawResponse, path == AgentPath);
                var normalized = Fields(frame);
                normalized["response"] = lastResponse;
                frame = Value(normalized);
            }
            if (type is "response.failed" or "response.cancelled" || error.ValueKind != JsonValueKind.Undefined)
            {
                var result = lastResponse.ValueKind == JsonValueKind.Object
                    ? Read<ResponseResult>(lastResponse, ResponseJson.Default) : new AgentResponses(request.Model!, Id).Result("failed");
                result.Status = "failed";
                var detail = HasError(frame) ? frame : HasError(lastResponse) ? lastResponse : error;
                result.Error = new() { Code = type == "response.cancelled" ? "cancelled" : "perplexity_error", Message = StreamFailure(detail).Message };
                yield return new ResponseFailed { Response = result, SequenceNumber = Integer(frame, "sequence_number") ?? 0 };
                yield break;
            }
            var part = Read<ResponseStreamPart>(frame, ResponseJson.Default);
            if (path == AgentPath && part is (ResponseCompleted or ResponseIncompleteEvent) && rawResponse.ValueKind == JsonValueKind.Object)
            {
                var result = part is ResponseCompleted completed ? completed.Response! : ((ResponseIncompleteEvent)part).Response!;
                var sequence = Integer(frame, "sequence_number") ?? 0;
                await foreach (var file in AgentFilesAsync(rawResponse, headers, ct))
                {
                    var index = result.Output?.Count() ?? 0;
                    var item = JsonSerializer.SerializeToElement<ResponseInputItem>(file, ResponseJson.Default).Deserialize<ResponseStreamItem>(ResponseJson.Default)!;
                    yield return new ResponseOutputItemDone { Item = item, OutputIndex = index, SequenceNumber = sequence++ };
                    result.Output = [.. result.Output ?? [], file];
                }
                part = part is ResponseCompleted ? new ResponseCompleted { SequenceNumber = sequence, Response = result }
                    : new ResponseIncompleteEvent { SequenceNumber = sequence, Response = result };
            }
            yield return part;
            if (type is "response.completed" or "response.incomplete") yield break;
        }
        if (error.ValueKind != JsonValueKind.Undefined) throw StreamFailure(error);
        throw new IOException("Perplexity Responses ended without a terminal event.");
    }

    private static (string Path, Dictionary<string, JsonElement> Body) ResponseBody(ResponseRequest request, bool stream)
    {
        var model = request.Model ?? throw new ProviderRequestException("A Perplexity model is required.");
        var agent = IsAgent(model);
        var body = NativeOptionsPayload.Build(request, Id, ResponseJson.Default, stream, mediaOptions: true, legacyMetadata: true);
        body["model"] = Value(Upstream(model));
        if (!agent) return (OrchestratorApi + "responses", body);

        // Agent uses response_format, not the Orchestrator Responses text.format envelope.
        if (body.Remove("text", out var text) && Property(text, "format") is { ValueKind: JsonValueKind.Object } format)
        {
            if (String(format, "type") == "json_schema")
            {
                var schema = Fields(format);
                schema.Remove("type");
                body.TryAdd("response_format", Value(new { type = "json_schema", json_schema = schema }));
            }
            else if (String(format, "type") != "text")
                throw new ProviderRequestException("Perplexity Agent requires a JSON schema for structured output.", 422);
        }
        if (body.Remove("include", out var include))
        {
            var native = Array(include).Where(item => item.ValueKind == JsonValueKind.String && item.GetString() != "reasoning.encrypted_content").ToArray();
            if (native.Length > 0) body["include"] = Value(native);
        }
        // Parallel function calls are governed by Agent rather than the Responses compatibility option.
        body.Remove("parallel_tool_calls");
        if (body.GetValueOrDefault("input") is { ValueKind: JsonValueKind.Array } input)
        {
            var items = JsonNode.Parse(input.GetRawText())!.AsArray();
            foreach (var item in items.OfType<JsonObject>().ToArray())
            {
                if ((string?)item["type"] is "mcp_call" && (string?)item["server_label"] == Id && (string?)item["name"] == "download_file"
                    && ((string?)item["id"])?.StartsWith("perplexity-file-", StringComparison.Ordinal) == true)
                { items.Remove(item); continue; }
                if ((string?)item["type"] != "message" || item["content"] is not JsonArray parts) continue;
                foreach (var part in parts.OfType<JsonObject>())
                    if ((string?)part["type"] == "output_text")
                    {
                        part["type"] = "input_text";
                        part.Remove("annotations");
                    }
            }
            body["input"] = Value(items);
        }
        return (AgentPath, body);
    }

    private async IAsyncEnumerable<ResponseMcpCallItem> AgentFilesAsync(JsonElement raw, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        const int byteLimit = 10 * 1024 * 1024;
        if (String(raw, "id") is not { } responseId || !ValidId(responseId)) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var remaining = byteLimit;
        foreach (var item in Array(Property(raw, "output")).Where(item => String(item, "type") == "share_file"))
        {
            if (seen.Count == 16 || remaining == 0) yield break;
            if (String(item, "file_id") is not { } id || !ValidId(id) || !seen.Add(id) || HasError(item)) continue;
            if (Integer(item, "size_bytes") > remaining) continue;
            var name = new string((String(item, "filename") ?? "file").Split('/', '\\').Last().Where(c => !char.IsControl(c)).Take(150).ToArray());
            ResponseMcpCallItem? artifact = null;
            try
            {
                using var client = clients.CreateClient(Id);
                using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/agent/{responseId}/files/{id}/content");
                Auth()(request.Headers);
                NativeHttp.ApplyHeaders(request, headers);
                using var downloaded = await NativeHttp.SendAsync(client, request, ct);
                if (downloaded.Content.Headers.ContentLength > remaining) continue;
                var type = downloaded.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
                await using var stream = await downloaded.Content.ReadAsStreamAsync(ct);
                var data = await BoundedBase64Async(stream, remaining, ct);
                var length = data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
                remaining -= length;
                var details = Value(new { file_id = id, filename = name, media_type = type, bytes = length });
                artifact = AgentWireMetadata.Activity(Id, $"perplexity-file-{Guid.NewGuid():N}", "download_file",
                    AgentWireMetadata.InlineFile(Id, data, type, details), new { file_id = id });
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or ProviderRequestException or IOException or OperationCanceledException)
            { /* The untouched share_file item still describes the provider artifact. */ }
            if (artifact is not null) yield return artifact;
        }

        static bool ValidId(string id) => id.Length is > 0 and <= 200 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    private static JsonElement NormalizeResponse(JsonElement raw, bool agent)
    {
        if (!agent || Property(raw, "usage") is not { ValueKind: JsonValueKind.Object } usage) return raw;
        var result = Fields(raw);
        var fields = Fields(usage);
        if (Property(usage, "input_tokens_details") is { ValueKind: JsonValueKind.Object } detail)
        {
            var tokens = Fields(detail);
            if (detail.TryGetProperty("cache_read_input_tokens", out var read)) tokens["cached_tokens"] = read;
            if (detail.TryGetProperty("cache_creation_input_tokens", out var write)) tokens["cache_write_tokens"] = write;
            fields["input_tokens_details"] = Value(tokens);
        }
        result["usage"] = Value(fields);
        return Value(result);
    }

    private async IAsyncEnumerable<ResponseStreamPart> OperationAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var context = request.Model == "context";
        var options = AgentResponses.Options(request, Id);
        // Native query arrays and URL lists are retained, and take precedence over a chat prompt.
        var field = context ? "urls" : "query";
        if (!options.ContainsKey(field))
        {
            if (context)
            {
                var message = request.Input?.Items?.LastOrDefault() as ResponseInputMessage;
                var urls = (message?.Content.Parts ?? []).OfType<InputFilePart>().Select(file => file.FileUrl)
                    .OfType<string>().ToList();
                var text = request.Input?.Text ?? message?.Content.Text ?? string.Join('\n', (message?.Content.Parts ?? []).OfType<InputTextPart>().Select(part => part.Text));
                urls.AddRange(text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                options[field] = Value(urls);
            }
            else options[field] = Value(AgentResponses.LatestText(request));
        }
        if (request.Tools?.Any() == true) throw new ProviderRequestException("Perplexity Search and Context do not execute chat tools.", 422);
        var target = options[field];
        if (context ? target.ValueKind != JsonValueKind.Array || target.GetArrayLength() is < 1 or > 50
                || Array(target).Any(item => item.ValueKind != JsonValueKind.String || !WebUrl(item.GetString()))
            : target.ValueKind == JsonValueKind.String ? string.IsNullOrWhiteSpace(target.GetString())
                : target.ValueKind != JsonValueKind.Array || target.GetArrayLength() == 0
                    || Array(target).Any(item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())))
            throw new ProviderRequestException(context ? "Perplexity Context requires 1–50 HTTP(S) URLs." : "Perplexity Search requires a query.", 422);

        var raw = await SendAsync(context ? "v1/context" : "search", options, headers, ct);
        var results = Property(raw, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Perplexity results.");
        var writer = new AgentResponses(request.Model!, Id, String(raw, "request_id") ?? String(raw, "id"));
        var output = results.GetRawText();
        var citations = Array(results).Where(result => WebUrl(String(result, "url")))
            .Select(result => (object)new { type = "url_citation", url = String(result, "url"),
                title = String(result, "title") ?? String(Property(result, "metadata"), "title") ?? String(result, "url"), start_index = 0, end_index = 0 }).ToArray();
        if (stream)
        {
            yield return writer.Created();
            foreach (var part in writer.Text(output, citations)) yield return part;
        }
        else writer.Add(writer.Message(output, citations));

        var nativeUsage = Property(raw, "usage");
        var usage = Fields(nativeUsage);
        if (!context)
        {
            var rate = String(Value(options), "search_type") == "fast" ? .001m : .005m;
            usage["cost"] = Value(new { total_cost = rate, currency = "USD" });
            usage["search_requests"] = Value(1);
        }
        else if (Integer(Property(nativeUsage, "criteria"), "input_tokens") is { } tokens)
        {
            usage["input_tokens"] = Value(tokens);
            usage["total_tokens"] = Value(tokens);
        }
        yield return writer.Finished(raw, Read<ResponseUsage>(Value(usage), ResponseJson.Default));
    }

    private static bool WebUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var url)
        && url.Scheme is "http" or "https" && string.IsNullOrEmpty(url.UserInfo);

    private static int? Integer(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var result) ? result : null;
}
