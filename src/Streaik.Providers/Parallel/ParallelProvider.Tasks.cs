using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ParallelAI;

internal sealed partial class ParallelProvider
{
    private const string Runs = "v1/tasks/runs";
    private static readonly HashSet<string> TaskControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "processor", "input", "model", "messages", "enable_events", "stream", "stream_options", "tools", "tool_choice",
        "task_spec", "previous_interaction_id", "interaction_id", "interactionId", "run", "run_id", "output", "result", "basis"
    };

    private async Task<ChatCompletion> CompleteTaskAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateTaskClient();
        var key = ApiKey();
        var run = await StartTaskAsync(client, request, headers, key, false, ct);
        var id = RunId(run);
        CheckRun(run, key);
        var result = await NativeHttp.GetAsync<JsonElement>(client, $"{Runs}/{Uri.EscapeDataString(id)}/result", ParallelAuth(key), ct);
        var output = TaskResult(result, run, key);
        return new() { Model = request.Model, Id = id, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Usage = output.Usage,
            AdditionalProperties = output.Metadata, Choices = [new() { Index = 0, FinishReason = "stop", Message = new()
            { Content = output.Text, Annotations = output.Citations } }] };
    }

    private async IAsyncEnumerable<ChatCompletionUpdate> StreamTaskAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateTaskClient();
        var key = ApiKey();
        var run = await StartTaskAsync(client, request, headers, key, true, ct);
        var id = RunId(run);
        var interactionId = String(run, "interaction_id");
        CheckRun(run, key);
        var path = $"{Runs}/{Uri.EscapeDataString(id)}";
        using var message = new HttpRequestMessage(HttpMethod.Get, path + "/events");
        message.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(message, headers);
        ParallelAuth(key)(message.Headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var terminal = default(JsonElement);
        yield return Frame(new() { Role = "assistant" });
        await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data.Equals("[DONE]", StringComparison.OrdinalIgnoreCase)) break;
            using var document = JsonDocument.Parse(data);
            var frame = document.RootElement;
            if (frame.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Parallel task event.");
            var type = String(frame, "type") ?? eventName;
            if (type is "error" or "task_run.error") throw TaskError(frame, key);
            if (type == "task_run.state")
            {
                var state = Property(frame, "run");
                if (state.ValueKind == JsonValueKind.Object)
                {
                    CheckRun(state, key);
                    run = state.Clone();
                    interactionId = String(state, "interaction_id") ?? interactionId;
                }
                if (String(run, "status") == "completed" && Property(frame, "output").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                {
                    terminal = frame.Clone();
                    break;
                }
            }
            if (type == "task_run.progress_stats" || type?.StartsWith("task_run.progress_msg.", StringComparison.Ordinal) == true)
            {
                var progress = Frame(new());
                progress.AdditionalProperties = new() { [ProgressKey] = NativeMediaOptions.SafeResult(frame, key) };
                yield return progress;
            }
        }

        if (terminal.ValueKind == JsonValueKind.Undefined)
            terminal = await NativeHttp.GetAsync<JsonElement>(client, path + "/result", ParallelAuth(key), ct);
        var output = TaskResult(terminal, run, key, id, interactionId);
        yield return Frame(new() { Content = output.Text, AdditionalProperties = output.Citations.Length == 0 ? null
            : new() { ["annotations"] = Value(output.Citations) } });
        var finish = Frame(new(), "stop");
        finish.Usage = output.Usage;
        finish.AdditionalProperties = output.Metadata;
        yield return finish;

        ChatCompletionUpdate Frame(ChatCompletionDelta delta, string? reason = null) => new()
        {
            Id = id, Model = request.Model, Created = created, Choices = [new() { Index = 0, Delta = delta, FinishReason = reason }]
        };
    }

    private HttpClient CreateTaskClient()
    {
        var client = CreateClient();
        // The slowest processor can take up to two hours. Downstream cancellation still stops the wait.
        client.Timeout = TimeSpan.FromMinutes(135);
        return client;
    }

    private static Task<JsonElement> StartTaskAsync(HttpClient client, ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        string key, bool stream, CancellationToken ct)
        => NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, Runs, TaskPayload(request, stream), ParallelAuth(key), headers, Json, ct);

    private static Dictionary<string, JsonElement> TaskPayload(ChatCompletionOptions request, bool stream)
    {
        if (request.Tools?.Any() == true || request.Functions?.Any() == true || request.NumberOfChoices is > 1
            || request.ToolChoiceOption is not (null or ChatCompletionToolChoiceMode { Mode: "none" }))
            throw new ProviderRequestException("Parallel Task Runs do not support Chat Completions tools or multiple choices. Configure native mcp_servers instead.", 422);
        var messages = request.Messages.ToArray();
        var last = messages.LastOrDefault(message => message.Role == "user") ?? throw new ProviderRequestException("Parallel Task Runs require a user message.");
        var input = RequireText(last.Content);
        if (string.IsNullOrWhiteSpace(input)) throw new ProviderRequestException("Parallel Task Runs require nonempty input.");
        var instructions = messages.Where(message => message.Role is "system" or "developer").Select(message => RequireText(message.Content));
        var scoped = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase), legacyMetadata: true);
        var payload = scoped.Where(pair => !TaskControls.Contains(pair.Key)).ToDictionary();
        payload["processor"] = Value(request.Model);
        payload["input"] = Value(string.Join("\n\n", instructions.Append(input)));
        payload["enable_events"] = Value(stream);

        var native = Value(scoped);
        var previous = String(native, "previous_interaction_id") ?? String(native, "interaction_id") ?? String(native, "interactionId");
        if (!string.IsNullOrWhiteSpace(previous)) payload["previous_interaction_id"] = Value(previous);

        var spec = scoped.GetValueOrDefault("task_spec");
        if (spec.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
            throw new ProviderRequestException("Parallel task_spec must be an object.");
        if (request.ResponseFormat is { } format)
        {
            var fields = spec.ValueKind == JsonValueKind.Object ? spec.Deserialize<Dictionary<string, JsonElement>>(Json)! : new();
            fields["output_schema"] = format switch
            {
                ChatCompletionResponseFormatText => Value(new { type = "text" }),
                ChatCompletionResponseFormatJsonObject => Value(new { type = "auto" }),
                ChatCompletionResponseFormatJsonSchema { JsonSchema.Schema: { ValueKind: JsonValueKind.Object } schema }
                    => Value(new { type = "json", json_schema = schema }),
                _ => throw new ProviderRequestException("Unsupported Parallel Task Run response_format.")
            };
            payload["task_spec"] = Value(fields);
        }
        else if (spec.ValueKind == JsonValueKind.Object) payload["task_spec"] = spec;
        return payload;
    }

    private sealed record TaskOutput(string Text, ChatCompletionAnnotation[] Citations, ChatCompletionUsage? Usage, Dictionary<string, JsonElement> Metadata);

    private static TaskOutput TaskResult(JsonElement body, JsonElement initial, string key, string? id = null, string? interactionId = null)
    {
        var run = Property(body, "run");
        CheckRun(body, key);
        if (run.ValueKind == JsonValueKind.Object) CheckRun(run, key);
        else run = initial;
        var output = Property(body, "output");
        if (output.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            || String(run, "status") is { } status && status is not ("completed" or "succeeded") && Property(body, "run").ValueKind == JsonValueKind.Object)
            throw new JsonException("Parallel did not return a completed task output.");
        var content = Property(output, "content");
        if (content.ValueKind == JsonValueKind.Undefined) content = output;
        // Keep structured output intact; unwrapping arbitrary fields would corrupt a client's output schema.
        content = NativeMediaOptions.SafeResult(content, key);
        var text = content.ValueKind == JsonValueKind.String ? content.GetString()! : content.GetRawText();
        var source = Property(body, "usage");
        if (source.ValueKind != JsonValueKind.Object) source = Property(run, "usage");
        if (source.ValueKind != JsonValueKind.Object) source = Property(output, "usage");
        ChatCompletionUsage? usage = null;
        if ((ProviderModelJson.ReadInt32(source, "input_tokens") ?? ProviderModelJson.ReadInt32(source, "prompt_tokens")) is >= 0 and { } input
            && (ProviderModelJson.ReadInt32(source, "output_tokens") ?? ProviderModelJson.ReadInt32(source, "completion_tokens")) is >= 0 and { } completion)
            usage = new() { PromptTokens = input, CompletionTokens = completion,
                TotalTokens = ProviderModelJson.ReadInt32(source, "total_tokens") ?? checked(input + completion) };
        var metadata = NativeTextTask.Metadata(Id, NativeMediaOptions.SafeResult(Value(new
        {
            run_id = id ?? RunId(initial), interaction_id = String(run, "interaction_id") ?? String(initial, "interaction_id") ?? interactionId,
            run, output, result = body
        }), key));
        return new(text, Citations(Property(output, "basis"), key, text.Length).ToArray(), usage, metadata);
    }

    private static IEnumerable<ChatCompletionAnnotation> Citations(JsonElement basis, string key, int end)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var field in Array(basis))
            foreach (var citation in Array(Property(field, "citations")))
            {
                var safe = NativeMediaOptions.SafeResult(citation, key);
                var url = String(safe, "url");
                if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")
                    || address.UserInfo.Length != 0 || !seen.Add(url!)) continue;
                yield return new() { UrlCitation = new() { Url = url!, Title = String(safe, "title") ?? url!, StartIndex = 0, EndIndex = end },
                    AdditionalProperties = new() { [Id] = safe } };
            }
    }

    private static string? Reasoning(JsonElement basis, string key)
    {
        var values = Array(basis).Select(item => ProviderErrorText.Sanitize(String(item, "reasoning"), [key])).OfType<string>().Distinct().ToArray();
        return values.Length > 0 ? string.Join("\n\n", values) : null;
    }

    private static string RunId(JsonElement run)
        => String(run, "run_id") is { Length: > 0 and <= 200 } id && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? id : throw new JsonException("Parallel did not return a valid task run ID.");

    private static void CheckRun(JsonElement run, string key)
    {
        if (String(run, "status") is "failed" or "cancelled" or "canceled" or "error" or "expired"
            || Property(run, "error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) throw TaskError(run, key);
    }

    private static IOException TaskError(JsonElement run, string key)
        => new(ProviderErrorText.Sanitize(String(run, "message") ?? String(run, "error") ?? String(Property(run, "error"), "message"), [key])
            ?? "Parallel Task Run failed.");
}
