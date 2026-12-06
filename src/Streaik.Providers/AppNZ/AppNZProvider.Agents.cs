using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AppNZProvider
{
    private const string TaskPath = "api/agents/tasks";
    private const string AgentToolName = "appnz_execute_task";
    private static readonly HashSet<string> AgentControls = new(StringComparer.OrdinalIgnoreCase)
    { "prompt", "taskId", "task_id", "sessionId", "session_id", "messages", "stream", "tools", "tool_choice", "previous_response_id" };

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsAgentModel(request.Model)) return await base.CompleteChatAsync(request, headers, ct);
        var payload = PrepareTask(AgentPrompt(request), request.AdditionalProperties);
        AgentSnapshot? last = null;
        await foreach (var snapshot in RunTaskAsync(payload, headers, ct)) last = snapshot;
        var result = last ?? throw new JsonException("AppNZ did not return a task.");
        return new() { Id = "chatcmpl_" + result.Id, Model = request.Model, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = TaskSummary(result) } }],
            AdditionalProperties = AgentMetadata(result) };
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!IsAgentModel(request.Model))
        {
            await foreach (var update in base.StreamChatAsync(request, headers, ct)) yield return update;
            yield break;
        }

        var payload = PrepareTask(AgentPrompt(request), request.AdditionalProperties);
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await foreach (var snapshot in RunTaskAsync(payload, headers, ct))
            yield return new() { Id = "chatcmpl_" + snapshot.Id, Model = request.Model, Created = created,
                Choices = [new() { Index = 0, FinishReason = snapshot.Terminal ? "stop" : null,
                    Delta = new() { Role = "assistant", Content = snapshot.Terminal ? TaskSummary(snapshot) : null } }],
                AdditionalProperties = AgentMetadata(snapshot) };
    }

    internal async IAsyncEnumerable<UIMessagePart> StreamVercelAgentAsync(ChatRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Tools?.Count > 0 || request.ToolChoice is not (null or "none" or "auto")) throw UnsupportedAgentTools();
        var latest = request.Messages.LastOrDefault(message => message.Role == Role.user);
        if (latest?.Parts.Any(part => part is not TextUIPart) == true) throw UnsupportedAgentAttachments();
        var prompt = string.Join('\n', (latest?.Parts ?? []).OfType<TextUIPart>().Select(part => part.Text));
        var options = request.ProviderMetadata is not null && request.ProviderMetadata.TryGetValue(Id, out var native)
            ? new Dictionary<string, JsonElement> { [Id] = JsonSerializer.SerializeToElement(native, Json) } : null;
        var payload = PrepareTask(prompt, options);
        var first = true;
        await foreach (var snapshot in RunTaskAsync(payload, headers, ct))
        {
            var callId = "appnz-task-" + snapshot.Id;
            Dictionary<string, Dictionary<string, object>?> providerMetadata = new() { [Id] = new() { ["raw"] = snapshot.Raw } };
            if (first)
            {
                first = false;
                yield return new ToolCallPart { ToolCallId = callId, ToolName = AgentToolName, Title = "Run AppNZ agent task", Dynamic = true,
                    ProviderExecuted = true, Input = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(payload, Json), ApiKey()),
                    ProviderMetadata = providerMetadata };
            }
            yield return new ToolOutputAvailablePart { ToolCallId = callId, ProviderExecuted = true, Dynamic = true, Preliminary = !snapshot.Terminal,
                Output = new { isError = snapshot.Failed, structuredContent = snapshot.Raw }, ProviderMetadata = providerMetadata };
            if (!snapshot.Terminal) continue;
            if (snapshot.Failed) yield return new ErrorUIPart { ErrorText = TaskSummary(snapshot) };
            yield return new FinishUIPart { FinishReason = snapshot.Failed ? "error" : "stop", MessageMetadata = new()
                { Model = request.Model, Usage = new(), Timestamp = DateTimeOffset.UtcNow, ProviderMetadata = RawMetadata(snapshot.Raw) } };
        }
    }

    private async IAsyncEnumerable<AgentSnapshot> RunTaskAsync(Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var monitoring = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = TimeSpan.FromMinutes(30);
        if (payload.TryGetValue("timeoutSeconds", out var limit))
        {
            if (limit.ValueKind != JsonValueKind.Number || !limit.TryGetDouble(out var seconds) || !double.IsFinite(seconds) || seconds is <= 0 or > 86400)
                throw new ProviderRequestException("AppNZ timeoutSeconds must be between 0 and 86400 seconds, excluding zero.");
            timeout = TimeSpan.FromSeconds(seconds);
        }
        monitoring.CancelAfter(timeout);
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await SendJsonAsync(client, key, HttpMethod.Post, TaskPath, payload, headers, monitoring.Token);
        var id = String(Property(raw, "task"), "id");
        if (!ValidReference(id)) throw new JsonException("AppNZ returned an invalid task ID.");
        var path = TaskPath + "/" + Uri.EscapeDataString(id!);
        var terminal = false;
        try
        {
            string? previous = null;
            while (true)
            {
                var task = Property(raw, "task");
                if (String(task, "id") != id) throw new JsonException("AppNZ returned a different task while polling.");
                var status = String(task, "status")?.ToLowerInvariant() ?? throw new JsonException("AppNZ did not return a task status.");
                terminal = status is "review" or "done" or "failed" or "cancelled" or "canceled";
                var serialized = raw.GetRawText();
                if (terminal || previous != serialized)
                    yield return new(id!, status, terminal, NativeMediaOptions.SafeResult(raw, key));
                if (terminal) yield break;
                previous = serialized;
                await Task.Delay(TimeSpan.FromMilliseconds(1500), monitoring.Token);
                raw = await SendJsonAsync(client, key, HttpMethod.Get, path, null, headers, monitoring.Token);
            }
        }
        finally
        {
            if (!terminal)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await SendJsonAsync(client, key, HttpMethod.Post, path + "/cancel", new { }, headers, cleanup.Token); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException) { }
            }
        }
    }

    private static string AgentPrompt(ChatCompletionOptions request)
    {
        var choice = JsonSerializer.SerializeToElement(request.ToolChoice, Json);
        if (request.Tools?.Any() == true || choice.ValueKind != JsonValueKind.Null
            && !(choice.ValueKind == JsonValueKind.String && choice.GetString() is "none" or "auto")) throw UnsupportedAgentTools();
        var latest = request.Messages.LastOrDefault(message => message.Role == "user");
        if (latest?.Content.Parts?.Any(part => part is not ChatMessageTextPart) == true) throw UnsupportedAgentAttachments();
        return latest?.Content.Text ?? string.Join('\n', (latest?.Content.Parts ?? []).OfType<ChatMessageTextPart>().Select(part => part.Text));
    }

    private static Dictionary<string, JsonElement> PrepareTask(string prompt, IReadOnlyDictionary<string, JsonElement>? options)
    {
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 20000)
            throw new ProviderRequestException("AppNZ requires a latest user prompt of 1–20,000 characters.");
        var payload = NativeMediaOptions.Read(Id, options, AgentControls);
        if (payload.Keys.FirstOrDefault(name => name.Equals("model", StringComparison.OrdinalIgnoreCase)) is { } modelName)
        {
            var model = payload[modelName];
            if (model.ValueKind != JsonValueKind.String || model.GetString() is null or "" or "agent" or "appnz/agent")
                throw new ProviderRequestException("The AppNZ task model must be an upstream model, not appnz/agent.");
            NativeMediaOptions.Set(payload, "model", model);
        }
        NativeMediaOptions.Set(payload, "prompt", prompt);
        return payload;
    }

    private static ProviderRequestException UnsupportedAgentTools() => new("AppNZ agent tasks do not accept client tools.", 422);
    private static ProviderRequestException UnsupportedAgentAttachments() => new("AppNZ agent tasks accept text, not attachments.", 422);
    private static string TaskSummary(AgentSnapshot result) => String(Property(result.Raw, "task"), result.Failed ? "error" : "summary")
        ?? $"AppNZ task {result.Status}.";
    private static Dictionary<string, JsonElement> AgentMetadata(AgentSnapshot snapshot) => new()
    { ["providerMetadata"] = JsonSerializer.SerializeToElement(RawMetadata(snapshot.Raw), Json) };
    private static Dictionary<string, JsonElement> RawMetadata(JsonElement raw) => NativeMediaOptions.Metadata(Id, new { raw });

    private sealed record AgentSnapshot(string Id, string Status, bool Terminal, JsonElement Raw)
    {
        public bool Failed => Status is "failed" or "cancelled" or "canceled";
    }
}
