using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Blackbox;

// Cloud task transport; the callers project these vendor events onto their own wire contracts.
internal sealed class BlackboxTasks(IHttpClientFactory clients, IProviderCredentials credentials)
{
    private const string Path = "api/tasks";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "prompt", "model", "input", "messages", "agent", "selectedAgent", "selectedModel", "stream", "action" };

    internal sealed record TaskStart(string Id, string Agent, string Variant, long CreatedAt, JsonElement Raw);
    internal sealed record TaskEnd(TaskStart Start, string Status, string Text, JsonElement State, JsonElement Task)
    {
        internal bool Succeeded => Status == "completed";
        internal string? Error => Succeeded ? null : String(TaskObject(Task), "error") ?? String(State, "error") ?? "BLACKBOX task did not complete successfully.";
        internal object Metadata => new { taskId = Start.Id, selectedAgent = Start.Agent, selectedModel = Start.Variant, status = Status, created = Start.Raw, state = State, task = Task };
    }
    internal sealed record TaskEvent(string Type, JsonElement Raw, string? Text = null, TaskStart? Start = null, TaskEnd? End = null);

    internal static bool Matches([NotNullWhen(true)] string? model) => model?.StartsWith("agent/", StringComparison.OrdinalIgnoreCase) == true;

    internal async IAsyncEnumerable<TaskEvent> RunAsync(string model, string prompt, IReadOnlyDictionary<string, JsonElement>? options,
        bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var parts = model.Split('/', StringSplitOptions.TrimEntries);
        if (parts.Length != 3 || !Matches(model) || parts[1].Length == 0 || parts[2].Length == 0)
            throw new ProviderRequestException("BLACKBOX agent models must use agent/{agent}/{variant}.", 422);
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("BLACKBOX requires a nonempty agent prompt.");
        var agent = parts[1].ToLowerInvariant();
        var variant = parts[2];
        var key = RequiredKey(credentials, BlackboxProvider.Id);
        var payload = NativeMediaOptions.ReadScoped(BlackboxProvider.Id, options, Controls);
        NativeMediaOptions.Set(payload, "prompt", prompt);
        NativeMediaOptions.Set(payload, "selectedAgent", agent);
        NativeMediaOptions.Set(payload, "selectedModel", variant);
        using var client = clients.CreateClient(BlackboxProvider.Cloud);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var token = timeout.Token;
        var created = await ReadAsync(HttpMethod.Post, Path, payload, token);
        var id = String(TaskObject(created), "id");
        // Only a task ID belongs in the path. Do not follow a URL supplied by the upstream task.
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || id.Length > 256)
            throw new JsonException("BLACKBOX returned an invalid task ID.");
        var taskPath = $"{Path}/{Uri.EscapeDataString(id)}";
        var start = new TaskStart(id, agent, variant, Timestamp(TaskObject(created), "createdAt") ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), created);
        var terminal = false;
        try
        {
            yield return new("created", created, Start: start);
            var streamed = new StringBuilder();
            if (stream)
            {
                using var request = Request(HttpMethod.Get, taskPath + "/stream?fromIndex=0&includeStatus=true", "text/event-stream", null);
                using var response = await NativeHttp.SendAsync(client, request, token);
                if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Expected BLACKBOX task events.");
                await foreach (var (eventName, raw) in ReadFramesAsync(response, token))
                {
                    var safe = NativeMediaOptions.SafeResult(raw, key);
                    var type = eventName ?? String(safe, "type") ?? "message";
                    var text = type == "log" ? String(Property(safe, "log"), "message") : null;
                    if (!string.IsNullOrWhiteSpace(text)) streamed.Append(text);
                    yield return new(type, safe, text);
                    if (type is "complete" or "error") break;
                }
            }
            JsonElement state;
            string status;
            do
            {
                state = await ReadAsync(HttpMethod.Get, taskPath + "/status", null, token);
                status = String(state, "status")?.ToLowerInvariant() ?? throw new JsonException("Missing BLACKBOX task status.");
                terminal = status is "completed" or "error" or "stopped" or "timeout" or "failed" or "cancelled" or "canceled";
                if (!terminal) await Task.Delay(TimeSpan.FromSeconds(2), token);
            } while (!terminal);
            var task = await ReadAsync(HttpMethod.Get, taskPath, null, token);
            var finalText = streamed.Length > 0 ? streamed.ToString() : ExtractText(TaskObject(task));
            yield return new("terminal", state, End: new(start, status, finalText, state, task));
        }
        finally
        {
            if (!terminal)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    using var stop = Request(HttpMethod.Patch, taskPath, "application/json", new { action = "stop" });
                    using var response = await client.SendAsync(stop, HttpCompletionOption.ResponseHeadersRead, cleanup.Token);
                }
                catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { }
            }
        }

        HttpRequestMessage Request(HttpMethod method, string path, string accept, object? body)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new("Bearer", key);
            request.Headers.Accept.ParseAdd(accept);
            if (body is not null) request.Content = JsonContent.Create(body, options: Json);
            return request;
        }

        async Task<JsonElement> ReadAsync(HttpMethod method, string path, object? body, CancellationToken token)
        {
            using var request = Request(method, path, "application/json", body);
            using var response = await NativeHttp.SendAsync(client, request, token);
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
            return NativeMediaOptions.SafeResult(raw, key, String(raw, "taskUrl"));
        }
    }

    internal static JsonElement TaskObject(JsonElement body) => Property(body, "task") is { ValueKind: JsonValueKind.Object } task ? task : body;

    internal static long? Timestamp(JsonElement body, string field)
        => DateTimeOffset.TryParse(String(body, field), out var date) ? date.ToUnixTimeSeconds() : null;

    private static string ExtractText(JsonElement task)
    {
        var followup = TextValues(Property(task, "followupMessages"), 5).Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => text.Trim()).Distinct().ToArray();
        if (followup.Length > 0) return string.Join("\n\n", followup);
        var logs = Array(Property(task, "logs")).ToArray();
        var answers = logs.Where(log => string.Equals(String(log, "contentType"), "agentResponse", StringComparison.OrdinalIgnoreCase))
            .Select(log => String(log, "message")?.Trim()).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
        return answers.Length > 0 ? string.Join("\n\n", answers)
            : string.Join('\n', logs.Select(log => String(log, "message")?.Trim()).Where(text => !string.IsNullOrWhiteSpace(text)));
    }

    private static IEnumerable<string> TextValues(JsonElement value, int depth)
    {
        if (depth <= 0) yield break;
        if (value.ValueKind == JsonValueKind.String) yield return value.GetString()!;
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                foreach (var text in TextValues(item, depth - 1)) yield return text;
        else if (value.ValueKind == JsonValueKind.Object)
            foreach (var item in value.EnumerateObject())
                if (item.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object
                    || item.Name.ToLowerInvariant() is "text" or "message" or "content" or "output" or "response")
                    foreach (var text in TextValues(item.Value, depth - 1)) yield return text;
    }

    private static async IAsyncEnumerable<(string? Event, JsonElement Data)> ReadFramesAsync(HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        string? type = null;
        var data = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrEmpty(line))
            {
                if (data.Length > 0)
                {
                    var raw = data.ToString().TrimEnd('\n');
                    if (raw == "[DONE]") yield break;
                    JsonElement value;
                    try { value = JsonSerializer.Deserialize<JsonElement>(raw); }
                    catch (JsonException) { value = JsonSerializer.SerializeToElement(raw); }
                    yield return (type, value);
                }
                if (line is null) yield break;
                type = null;
                data.Clear();
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal)) type = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal)) data.Append(line.AsSpan(5).TrimStart()).Append('\n');
        }
    }
}
