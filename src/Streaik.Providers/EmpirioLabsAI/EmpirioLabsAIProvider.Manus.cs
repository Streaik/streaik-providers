using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EmpirioLabsAI;

internal sealed partial class EmpirioLabsAIProvider
{
    private const string ManusTool = "empiriolabs_agent_task";
    private static readonly HashSet<string> ManusFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "attachments", "task_id", "taskId", "stream", "tools", "tool_choice" };

    internal async IAsyncEnumerable<UIMessagePart> StreamManusAsync(ChatRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Tools?.Count > 0 || request.ToolChoice is not (null or "none" or "auto"))
            throw new ProviderRequestException("EmpirioLabsAI Manus does not accept client tools.", 422);
        var latest = request.Messages.LastOrDefault(message => message.Role == Role.user);
        var text = string.Join('\n', (latest?.Parts ?? []).OfType<TextUIPart>().Select(part => part.Text).Where(value => !string.IsNullOrWhiteSpace(value)));
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("EmpirioLabsAI Manus requires text in the latest user message.");
        var files = (latest?.Parts ?? []).OfType<FileUIPart>().ToArray();
        if (files.Length > 10) throw new ProviderRequestException("EmpirioLabsAI Manus accepts up to 10 attachments.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderMetadata, ManusFields);
        Set(payload, "model", Manus);
        Set(payload, "input", text);
        Set(payload, "stream", true);
        if (files.Length > 0) Set(payload, "attachments", files.Select(Attachment).ToArray());
        var continuation = FindTaskId(request.ProviderMetadata?.GetValueOrDefault(Id) ?? default)
            ?? request.Messages.Where(message => message.Role == Role.assistant).Reverse().SelectMany(message => message.Parts.OfType<ToolInvocationPart>().Reverse())
                .Where(tool => tool.ProviderExecuted == true && (tool.ToolName == ManusTool || tool.Type == $"tool-{ManusTool}"))
                .Select(tool => tool.Output is null ? null : FindTaskId(JsonSerializer.SerializeToElement(tool.Output, Json)))
                .FirstOrDefault(id => id is not null);
        if (continuation is not null)
        {
            if (!ValidId(continuation)) throw new ProviderRequestException("Invalid EmpirioLabsAI Manus continuation ID.");
            Set(payload, "task_id", continuation);
        }

        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "agents/run") { Content = JsonContent.Create(payload, options: Json) };
        ChatAuth()(outbound.Headers);
        outbound.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var token = timeout.Token;
        var id = $"empiriolabs-agent-{Guid.NewGuid():N}";
        string? taskId = null;
        var emitted = new StringBuilder();
        var opened = false;
        var terminal = false;
        try
        {
            using var response = await NativeHttp.SendAsync(client, outbound, token);
            yield return new ToolCallPart { ToolCallId = id, ToolName = ManusTool, Title = "EmpirioLabsAI Manus task", ProviderExecuted = true,
                Input = new { model = Manus, input = text, attachments = files.Length } };
            JsonElement task = default;
            string? status = null;
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                task = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
                Update(task, null);
            }
            else
            {
                await foreach (var (name, frame) in FramesAsync(response, token))
                {
                    task = frame;
                    Update(frame, name);
                    if (!terminal) yield return Activity(frame, true);
                    var fragment = name?.Contains("status", StringComparison.OrdinalIgnoreCase) == true || terminal ? null
                        : FindText(frame, "delta", "text_delta", "content_delta", "message", "text")
                            ?? (name?.Contains("output", StringComparison.OrdinalIgnoreCase) == true ? FindText(frame, "output") : null);
                    if (!string.IsNullOrEmpty(fragment))
                    {
                        if (emitted.Length + fragment.Length > 4_000_000) throw new IOException("EmpirioLabsAI Manus output exceeds the size limit.");
                        if (!opened) { opened = true; yield return new TextStartUIMessageStreamPart { Id = id }; }
                        emitted.Append(fragment);
                        yield return new TextDeltaUIMessageStreamPart { Id = id, Delta = SafeText(fragment) };
                    }
                    if (terminal) break;
                }
            }
            if (taskId is null) throw new JsonException("EmpirioLabsAI Manus returned no task ID.");
            var poll = payload.TryGetValue("poll_interval_seconds", out var interval) && interval.ValueKind == JsonValueKind.Number
                && interval.TryGetDouble(out var seconds) && double.IsFinite(seconds) ? TimeSpan.FromSeconds(Math.Clamp(seconds, 0.25, 30)) : TimeSpan.FromSeconds(3);
            while (!terminal || status == "completed" && !HasTaskResult(task))
            {
                if (!terminal && task.ValueKind == JsonValueKind.Object) yield return Activity(task, true);
                if (!terminal) await Task.Delay(poll, token);
                task = (await ReadAsync(HttpMethod.Get, $"agents/{taskId}", null, headers, token)).Body;
                Update(task, null);
                if (terminal) break;
            }

            var complete = status == "completed";
            var output = FindText(task, "output");
            if (!string.IsNullOrEmpty(output))
            {
                var previous = emitted.ToString();
                var remaining = output.StartsWith(previous, StringComparison.Ordinal) ? output[previous.Length..] : output;
                if (remaining.Length > 0)
                {
                    if (!opened) { opened = true; yield return new TextStartUIMessageStreamPart { Id = id }; }
                    yield return new TextDeltaUIMessageStreamPart { Id = id, Delta = SafeText(remaining) };
                }
            }
            if (opened) yield return new TextEndUIMessageStreamPart { Id = id };
            if (complete)
            {
                foreach (var artifact in Array(FindField(task, "artifacts")))
                {
                    if (String(artifact, "url") is not { Length: > 0 } url) continue;
                    try { PublicMediaDelivery.RequirePublicHttpsUri(url); }
                    catch (IOException) { continue; }
                    yield return new FileUIPart { Url = url, Filename = String(artifact, "filename") ?? String(artifact, "type"),
                        MediaType = String(artifact, "mime_type") ?? "application/octet-stream",
                        ProviderMetadata = new() { [Id] = new() { ["task_id"] = taskId, ["artifact"] = SafeMedia(artifact) } } };
                }
            }
            yield return Activity(task, false);
            if (!complete) yield return new ErrorUIPart { ErrorText = Error(task) };
            yield return new FinishUIPart { FinishReason = complete ? "stop" : "error", MessageMetadata = new() { Model = request.Model,
                Timestamp = DateTimeOffset.UtcNow, Usage = new(), ProviderMetadata = NativeMediaOptions.Metadata(Id, new { task_id = taskId, status, task = SafeMedia(task) }) } };

            void Update(JsonElement body, string? name)
            {
                if (FindTaskId(body) is { } received)
                {
                    if (!ValidId(received) || taskId is not null && taskId != received) throw new JsonException("Invalid EmpirioLabsAI Manus task ID.");
                    taskId = received;
                }
                status = FindText(body, "status")?.ToLowerInvariant() ?? StatusFromEvent(name) ?? status;
                terminal = status == "completed" || Failed(status);
            }
        }
        finally
        {
            if (taskId is not null && !terminal)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await PostAsync($"agents/{taskId}/stop", [], headers, cleanup.Token); }
                catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or JsonException) { }
            }
        }

        ToolOutputAvailablePart Activity(JsonElement frame, bool preliminary) => new() { ToolCallId = id, ProviderExecuted = true,
            Preliminary = preliminary, Output = SafeMedia(frame), ProviderMetadata = new() { [Id] = new() { ["task_id"] = taskId ?? "" } } };
        string SafeText(string value) => value.Replace(ApiKey(), "[redacted]", StringComparison.Ordinal);
    }

    private static object Attachment(FileUIPart file)
    {
        if (!file.Url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) PublicMediaDelivery.RequirePublicHttpsUri(file.Url);
        return new { url = file.Url, filename = file.Filename, mime_type = file.MediaType };
    }

    private static string? FindTaskId(JsonElement node) => FindText(node, "task_id", "taskId", "empiriolabsai.agent.task_id");
    private static string? StatusFromEvent(string? name) => name is null ? null : new[] { "queued", "running", "completed", "failed", "stopped" }
        .FirstOrDefault(status => name.Contains(status, StringComparison.OrdinalIgnoreCase));
    private static bool HasTaskResult(JsonElement task) => new[] { "output", "artifacts", "usage" }.Any(field => FindField(task, field).ValueKind != JsonValueKind.Undefined);

    private static string? FindText(JsonElement node, params string[] fields)
    {
        foreach (var field in fields)
            if (FindField(node, field) is { ValueKind: JsonValueKind.String } value && value.GetString() is { Length: > 0 } text) return text;
        return null;
    }

    private static JsonElement FindField(JsonElement node, string name)
    {
        var field = Property(node, name);
        if (field.ValueKind != JsonValueKind.Undefined) return field;
        var children = node.ValueKind == JsonValueKind.Object ? node.EnumerateObject().Select(property => property.Value) : Array(node);
        foreach (var child in children)
            if (FindField(child, name) is { ValueKind: not JsonValueKind.Undefined } found) return found;
        return default;
    }
}
