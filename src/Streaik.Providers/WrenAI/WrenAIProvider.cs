using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.WrenAI;

public static class WrenAIRegistration
{
    public static IServiceCollection AddWrenAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WrenAIProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://cloud.getwren.ai/api/v2/");
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        return services.AddProvider<WrenAIProvider>(WrenAIProvider.Id);
    }
}

internal sealed class WrenAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "wrenai";
    private const string Ask = "stream/agent_ask";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "request", "operation", "timeoutSeconds", "idempotencyKey", "sessionProperties", "threadResponseId", "stream",
        "authorization", "api-key", "api_key", "apiKey", "x-api-key", "headers" };
    private static readonly HashSet<string> ReplayMetadata = new(StringComparer.OrdinalIgnoreCase)
    { "status", "events", "event", "result", "checkpoint", "usage", "answerId", "version", "session_id", "trace_id" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } value || SplitKey(value) is not ({ } org, { Length: > 0 } key)) yield break;
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var result = await NativeHttp.GetAsync<JsonElement>(client, $"projects?orgId={Uri.EscapeDataString(org)}", NativeHttp.Bearer(key), deadline.Token);
        var list = result.ValueKind == JsonValueKind.Array ? result : Property(result, "data");
        if (list.ValueKind != JsonValueKind.Array) list = Property(result, "projects");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(list))
            if (Reference(item, "id", "projectId") is { Length: > 0 } project && !project.Contains('/') && seen.Add(project)
                && string.Equals(String(item, "projectType") ?? String(item, "type") ?? "AGENTIC", "AGENTIC", StringComparison.OrdinalIgnoreCase))
                yield return new() { Id = $"projects/{project}", Name = String(item, "displayName") ?? String(item, "name") ?? project,
                    Type = "language", OwnedBy = Id, Description = String(item, "description"), Tags = ["agent"] };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, headers, checkpointReturn: true, ct))
            switch (part)
            {
                case ResponseCompleted { Response: { } response }: return response;
                case ResponseIncompleteEvent { Response: { } response }: return response;
                case ResponseFailed { Response: { } response }: return response;
            }
        throw new IOException("Wren AI did not return a terminal response.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, headers, checkpointReturn: false, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        bool checkpointReturn, [EnumeratorCancellation] CancellationToken ct)
    {
        var project = Project(request.Model);
        var (_, key) = SplitKey(RequiredKey(credentials, Id));
        if (string.IsNullOrWhiteSpace(key)) throw new ProviderRequestException("A Wren AI API key is required.", 401);
        var options = Options(request);
        var operation = Text(options, "operation") ?? "ask";
        var timeout = options["timeoutSeconds"] is null ? 7200
            : options["timeoutSeconds"] is JsonValue seconds && seconds.TryGetValue<int>(out var value) && value is >= 1 and <= 86400
                ? value : throw new ProviderRequestException("Wren AI timeoutSeconds must be 1–86400.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        var token = deadline.Token;
        using var client = clients.CreateClient(Id);
        var wire = new AgentResponses($"projects/{project}", Id);
        var meta = new Dictionary<string, object?> { ["projectId"] = project };
        var body = options["request"] switch
        {
            null => new JsonObject(),
            JsonObject raw => (JsonObject)raw.DeepClone(),
            _ => throw new ProviderRequestException("Wren AI request must be a JSON object.")
        };
        Default(body, "projectId", long.TryParse(project, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? JsonValue.Create(number) : JsonValue.Create(project));

        if (operation != "ask")
        {
            var turn = Reference(options, "threadResponseId") ?? Reference(body, "threadResponseId")
                ?? throw new ProviderRequestException("Wren AI requires threadResponseId for this operation.");
            if (string.IsNullOrWhiteSpace(turn) || turn is "." or "..")
                throw new ProviderRequestException("Invalid Wren AI threadResponseId.");
            var path = $"{Ask}/{Uri.EscapeDataString(turn)}/";
            if (operation == "answer")
                foreach (var name in new[] { "questionId", "answers", "freeText" })
                    if (options.ContainsKey(name)) Default(body, name, options[name]?.DeepClone());
            var queryProject = Reference(body, "projectId") ?? project;
            var (method, endpoint) = operation switch
            {
                "answer" => (HttpMethod.Post, path + "user_input"),
                "cancel" => (HttpMethod.Post, path + "cancellation"),
                "status" or "result" => (HttpMethod.Get, path + operation + $"?projectId={Uri.EscapeDataString(queryProject)}"),
                _ => throw new ProviderRequestException("Unknown Wren AI operation.")
            };
            using var sideRequest = method == HttpMethod.Post
                ? NativeHttp.Post(endpoint, body, NativeHttp.Bearer(key), headers, Json, "application/json")
                : new HttpRequestMessage(HttpMethod.Get, endpoint);
            if (method == HttpMethod.Get) { sideRequest.Headers.Authorization = new("Bearer", key); NativeHttp.ApplyHeaders(sideRequest, headers); }
            using var sideResponse = await NativeHttp.SendAsync(client, sideRequest, token);
            var text = await sideResponse.Content.ReadAsStringAsync(token);
            var result = string.IsNullOrWhiteSpace(text) ? JsonSerializer.SerializeToElement(new { }) : ParseFrame(text);
            meta["threadResponseId"] = turn;
            meta["operation"] = operation;
            meta["result"] = NativeMediaOptions.SafeResult(result, key);
            yield return wire.Created();
            yield return wire.InProgress(meta);
            yield return wire.Finished(meta);
            yield break;
        }

        if (request.Instructions is not null || request.Input?.Items?.OfType<ResponseInputMessage>().Any(m => m.Role is ResponseRole.System or ResponseRole.Developer) == true
            || request.Temperature is not null || request.TopP is not null || request.MaxToolCalls is not null || request.ParallelToolCalls is true
            || request.PreviousResponseId is not null || request.Tools?.Any() == true || request.ToolChoice is not null)
            throw new ProviderRequestException("Wren AI projects own their instructions and tools. Use native thread and agent options rather than Responses controls.", 422);
        var question = body.ContainsKey("question") ? null : AgentResponses.LatestText(request);
        if (!body.ContainsKey("question"))
        {
            if (string.IsNullOrWhiteSpace(question)) throw new ProviderRequestException("A Wren AI question is required.");
            body["question"] = question;
        }
        foreach (var (name, field) in options)
            if (!Controls.Contains(name) && !ReplayMetadata.Contains(name)) Default(body, name, field?.DeepClone());
        using var outbound = NativeHttp.Post(Ask, body, NativeHttp.Bearer(key), headers, Json, "text/event-stream");
        AddHeader(outbound, "Idempotency-Key", Text(options, "idempotencyKey"));
        AddHeader(outbound, "X-Wren-Session-Properties", options["sessionProperties"] is JsonObject properties
            ? string.Join(',', properties.Select(p => $"{p.Key}={p.Value}")) : Text(options, "sessionProperties"));
        using var upstream = await NativeHttp.SendAsync(client, outbound, token);
        yield return wire.Created();

        var frames = new List<object>();
        var reasoning = new Dictionary<string, Block>(StringComparer.Ordinal);
        var answers = new Dictionary<string, Block>(StringComparer.Ordinal);
        var tools = new Dictionary<string, (int Index, ResponseMcpCallItem Item)>(StringComparer.Ordinal);
        var rawLength = 0L;
        var complete = false;
        var paused = false;
        string? failure = null;
        ResponseUsage? usage = null;
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(upstream, token))
        {
            if (data == "[DONE]") break;
            if ((rawLength += data.Length) > 16 * 1024 * 1024) throw new IOException("Wren AI turn exceeded the metadata size limit.");
            var raw = NativeMediaOptions.SafeResult(ParseFrame(data), key);
            var type = name ?? "message";
            var frame = new { @event = type, data = raw };
            frames.Add(frame);
            var block = Reference(raw, "block_id") ?? "0";
            if (type is "init" or "done" or "user_question" or "agent_form" or "plan_review")
                foreach (var field in new[] { "threadId", "threadResponseId", "answerId", "version", "session_id", "trace_id" })
                    if (Property(raw, field).ValueKind != JsonValueKind.Undefined) meta[field] = Property(raw, field);
            if (type is "user_question" or "agent_form" or "plan_review")
            {
                meta["checkpoint"] = frame;
                meta["status"] = "input_required";
                paused = true;
            }
            yield return wire.InProgress(new Dictionary<string, object?>(meta) { ["event"] = frame });

            switch (type)
            {
                case "thinking":
                    if (!reasoning.TryGetValue(block, out var thinking))
                    {
                        reasoning[block] = thinking = new(wire.NextIndex, $"wrenai-reasoning-{wire.NextIndex}");
                        yield return wire.StartReasoning(thinking.Id);
                    }
                    var thought = String(raw, "content") ?? "";
                    thinking.Text.Append(thought);
                    yield return wire.ReasoningDelta(thinking.Index, thought, thinking.Id);
                    break;
                case "thinking_done":
                    foreach (var open in reasoning.Values)
                        foreach (var part in wire.EndReasoning(open.Index, open.Text.ToString(), open.Id)) yield return part;
                    reasoning.Clear();
                    break;
                case "answer":
                    if (!answers.TryGetValue(block, out var answer))
                    {
                        answers[block] = answer = new(wire.NextIndex, $"wrenai-answer-{wire.NextIndex}");
                        foreach (var part in wire.StartText(answer.Id)) yield return part;
                    }
                    var delta = String(raw, "content") ?? "";
                    answer.Text.Append(delta);
                    yield return wire.TextDelta(answer.Index, delta, answer.Id);
                    break;
                case "tool_call" when Reference(raw, "id") is { } callId && !tools.ContainsKey(callId):
                    var input = Property(raw, "input");
                    var call = new ResponseMcpCallItem { Id = callId, ServerLabel = Id, Name = String(raw, "name") ?? "tool", Status = "in_progress",
                        Arguments = input.ValueKind == JsonValueKind.Undefined ? JsonSerializer.Serialize(new { sql = String(raw, "sql") }, Json) : input.GetRawText() };
                    tools.Add(callId, (wire.NextIndex, call));
                    yield return wire.StartTool(call);
                    break;
                case "tool_result" when Reference(raw, "id") is { } resultId:
                    var error = Property(raw, "error");
                    var tool = tools.Remove(resultId, out var pending) ? pending.Item : new ResponseMcpCallItem
                        { Id = resultId, Name = String(raw, "name") ?? "tool", ServerLabel = Id, Arguments = "{}" };
                    var ended = new ResponseMcpCallItem { Id = tool.Id, Name = tool.Name, ServerLabel = Id, Arguments = tool.Arguments,
                        Output = raw, Error = error.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : error,
                        Status = error.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "completed" : "failed" };
                    if (pending.Item is not null) yield return wire.EndTool(pending.Index, ended);
                    else foreach (var part in wire.Tool(ended)) yield return part;
                    break;
                case "error":
                    failure = String(raw, "message") ?? raw.GetRawText();
                    break;
                case "done":
                    var reported = Property(raw, "usage");
                    if (reported.ValueKind == JsonValueKind.Object) { meta["usage"] = reported; usage = ReadUsage(reported); }
                    complete = true;
                    break;
            }
            if (complete || failure is not null || paused && checkpointReturn) break;
        }
        foreach (var open in reasoning.Values)
            foreach (var part in wire.EndReasoning(open.Index, open.Text.ToString(), open.Id)) yield return part;
        foreach (var open in answers.Values)
            foreach (var part in wire.EndText(open.Index, open.Text.ToString(), itemId: open.Id)) yield return part;
        meta["events"] = frames;
        if (failure is not null || !complete && !paused)
        {
            meta["status"] = "failed";
            yield return wire.Failed(meta, failure ?? "Wren AI closed the stream before completing the turn.", usage);
        }
        else if (!complete)
        {
            var checkpoint = wire.Result("incomplete", meta, usage);
            checkpoint.IncompleteDetails = JsonSerializer.SerializeToElement(new { reason = "input_required" }, Json);
            yield return wire.Incomplete(checkpoint);
        }
        else
        {
            meta["status"] = "completed";
            yield return wire.Finished(meta, usage);
        }
    }

    private static JsonObject Options(ResponseRequest request)
    {
        var result = new JsonObject();
        if (request.Metadata?.TryGetValue(Id, out var legacy) == true) Merge(JsonSerializer.SerializeToElement(legacy, Json));
        if (request.AdditionalProperties?.TryGetValue("providerMetadata", out var metadata) == true
            && Property(metadata, Id) is { ValueKind: not JsonValueKind.Undefined } scoped) Merge(scoped);
        if (request.AdditionalProperties?.TryGetValue(Id, out var direct) == true) Merge(direct);
        if (request.AdditionalProperties?.TryGetValue("providerOptions", out var options) == true
            && Property(options, Id) is { ValueKind: not JsonValueKind.Undefined } native) Merge(native);
        return result;

        void Merge(JsonElement options)
        {
            if (options.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Wren AI options must be a JSON object.");
            foreach (var field in options.EnumerateObject()) result[field.Name] = Copy(field.Value);
        }
    }

    private static string Project(string? model)
        => model?.Split('/') is ["projects", { Length: > 0 } project] && !string.IsNullOrWhiteSpace(project) ? project
            : throw new ProviderRequestException("Select a Wren AI model of the form wrenai/projects/{projectId}.");

    private static (string? Org, string Key) SplitKey(string key)
        => key.IndexOf(':') is > 0 and var split && long.TryParse(key.AsSpan(0, split), out _) ? (key[..split], key[(split + 1)..]) : (null, key);

    private static void Default(JsonObject obj, string name, JsonNode? value) { if (!obj.ContainsKey(name)) obj[name] = value; }
    private static string? Text(JsonObject obj, string name) => obj[name] is JsonValue val && val.TryGetValue<string>(out var text) ? text : null;
    private static string? Reference(JsonObject obj, string name) => obj[name] is JsonValue val ? val.ToString() : null;
    private static string? Reference(JsonElement obj, params string[] names)
        => names.Select(name => Property(obj, name)).FirstOrDefault(value => value.ValueKind is JsonValueKind.String or JsonValueKind.Number) is { ValueKind: not JsonValueKind.Undefined } value
            ? value.ToString() : null;

    private static JsonElement ParseFrame(string data)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(data); }
        catch (JsonException) { return JsonSerializer.SerializeToElement(data, Json); }
    }

    private static void AddHeader(HttpRequestMessage request, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (value.Contains('\r') || value.Contains('\n')) throw new ProviderRequestException($"Invalid Wren AI {name}.");
        request.Headers.Add(name, value);
    }

    private static ResponseUsage ReadUsage(JsonElement raw)
    {
        int? Count(params string[] names)
        {
            foreach (var name in names)
                if (Property(raw, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count)) return count;
            return null;
        }
        var input = Count("input_tokens", "inputTokens", "prompt_tokens", "promptTokens");
        var output = Count("output_tokens", "outputTokens", "completion_tokens", "completionTokens");
        return new() { InputTokens = input, OutputTokens = output, TotalTokens = Count("total_tokens", "totalTokens") ?? input + output, Raw = raw };
    }

    private sealed record Block(int Index, string Id) { internal StringBuilder Text { get; } = new(); }
}
