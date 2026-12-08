using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Ainvented;

internal sealed partial class AinventedProvider
{
    private static readonly HashSet<string> OperationControls = new(StringComparer.OrdinalIgnoreCase)
    { "stream", "store", "background", "input", "messages", "action", "session_id", "previous_response_id", "conversation" };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (writer, tool, text, metadata, usage, failed) = await ExecuteAsync(request, headers, ct);
        writer.Add(tool);
        if (text is { Length: > 0 }) writer.Add(writer.Message(text));
        if (!failed) return writer.Complete(metadata, usage);
        var result = writer.Result("failed", metadata, usage);
        result.Error = new() { Code = "ainvented_operation_failed", Message = "The Ainvented operation failed." };
        return result;
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (writer, tool, text, metadata, usage, failed) = await ExecuteAsync(request, headers, ct);
        yield return writer.Created();
        foreach (var part in writer.Tool(tool)) yield return part;
        if (text is { Length: > 0 }) foreach (var part in writer.Text(text)) yield return part;
        yield return failed ? writer.Failed(metadata, "The Ainvented operation failed.", usage) : writer.Finished(metadata, usage);
    }

    private async Task<(AgentResponses Writer, ResponseMcpCallItem Tool, string? Text, object Metadata, ResponseUsage? Usage, bool Failed)> ExecuteAsync(
        ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = request.Model!;
        var key = ApiKey();
        using var client = CreateClient();
        var scope = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, OperationControls);
        string name;
        string? requestId = null;
        object input;
        JsonElement raw;
        if (model == "workflow")
        {
            name = "execute_ainvented_workflow";
            input = new { workflow = true };
            raw = await Post("workflows/execute", options);
        }
        else
        {
            if (!model.StartsWith("task/", StringComparison.Ordinal) || !ValidSegment(model[5..]))
                throw new ProviderRequestException("Invalid Ainvented task ID.");
            var task = model[5..];
            var session = ReadString(scope, "session_id") ?? AgentWireMetadata.Continuation(request, Id, "run_ainvented_task", ReceiptPrefix, "session_id");
            var action = ReadString(scope, "action");
            var path = "tasks/" + Uri.EscapeDataString(task);
            input = new { task_id = task };
            if (action == "runs")
            {
                name = "list_ainvented_task_runs";
                raw = await NativeHttp.GetAsync<JsonElement>(client, path + "/runs" + (session is null ? "" : "?session_id=" + Uri.EscapeDataString(session)), Bearer(key), ct);
            }
            else
            {
                if (action is not (null or "run")) throw new ProviderRequestException("Ainvented task action must be run or runs.");
                name = "run_ainvented_task";
                options.Remove("model");
                if (session is not null) NativeMediaOptions.Set(options, "session_id", session);
                var messages = TaskMessages(request);
                if (messages.Count > 0) NativeMediaOptions.Set(options, "messages", messages);
                raw = await Post(path + "/run", options);
            }
        }

        raw = NativeMediaOptions.SafeResult(raw, key);
        var value = model == "workflow" ? Property(raw, "output") : Property(raw, "result");
        if (value.ValueKind == JsonValueKind.Undefined && model != "workflow") value = Property(raw, "data");
        var text = value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        var failed = String(raw, "status") is "error" or "failed" || Property(raw, "success").ValueKind == JsonValueKind.False;
        var tool = AgentWireMetadata.Activity(Id, ReceiptPrefix + Guid.NewGuid().ToString("N"), name, raw, input, failed);
        var usage = Property(raw, "prompt_tokens").ValueKind == JsonValueKind.Number || Property(raw, "completion_tokens").ValueKind == JsonValueKind.Number
            ? JsonSerializer.SerializeToElement(new { input_tokens = Token(raw, "prompt_tokens"), output_tokens = Token(raw, "completion_tokens"),
                total_tokens = (long)Token(raw, "prompt_tokens") + Token(raw, "completion_tokens") }, Json).Deserialize<ResponseUsage>(ResponseJson.Default) : null;
        return (new(model, Id), tool, text, new { raw, request_id = requestId }, usage, failed);

        async Task<JsonElement> Post(string path, Dictionary<string, JsonElement> body)
        {
            var (result, responseHeaders) = await NativeHttp.PostJsonAsync(client, path, body, Bearer(key), headers, Json, ct);
            requestId = responseHeaders.GetValueOrDefault("X-Request-Id");
            return result;
        }
    }

    private static string? ReadString(IReadOnlyDictionary<string, JsonElement> options, string name)
        => !options.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null ? null : value.ValueKind == JsonValueKind.String
            ? value.GetString() : throw new ProviderRequestException($"Ainvented {name} must be a string.");

    private static int Token(JsonElement raw, string field) => Property(raw, field) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var tokens) ? tokens : 0;

    private static List<object> TaskMessages(ResponseRequest request)
    {
        var result = new List<object>();
        if (!string.IsNullOrEmpty(request.Instructions)) result.Add(new { role = "system", content = request.Instructions });
        if (request.Input?.Text is { } text) result.Add(new { role = "user", content = text });
        foreach (var item in request.Input?.Items ?? [])
            if (item is ResponseInputMessage message)
            {
                var role = message.Role.ToString().ToLowerInvariant();
                if (message.Content.Text is { } content) result.Add(new { role, content });
                else result.Add(new { role, content = (message.Content.Parts ?? []).Select(Part).ToArray() });
            }
        return result;

        static object Part(ResponseContentPart part) => part switch
        {
            InputTextPart text => new { type = "text", text = text.Text },
            OutputTextPart text => new { type = "text", text = text.Text },
            InputImagePart image => new { type = "image_url", image_url = new { url = image.ImageUrl, detail = image.Detail } },
            InputFilePart file when file.FileUrl is null => new { type = "file", file = new { file_data = file.FileData, file_id = file.FileId, filename = file.Filename } },
            _ => throw new ProviderRequestException("Unsupported Ainvented task message content.", 422)
        };
    }
}
