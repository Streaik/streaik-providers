using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AgentContainerRegistration
{
    public static IServiceCollection AddAgentContainer(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AgentContainerProvider.Id, "https://agentcontainer.co/api/v1/");
        PublicMediaDelivery.AddClient(services, AgentContainerProvider.TransferClient);
        return services.AddProvider<AgentContainerProvider>(AgentContainerProvider.Id);
    }
}

internal sealed partial class AgentContainerProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "agentcontainer";
    internal const string TransferClient = "agentcontainer-transfer";
    private const string ConversationTool = "create_agentcontainer_conversation";
    private const string TaskTool = "dispatch_agentcontainer_task";
    private static readonly HashSet<string> OptionsReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "agent", "agentId", "agent_id", "mode" };
    private static readonly HashSet<string> RequestControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "stream", "agent", "agentId", "agent_id", "mode", "taskId", "task_id", "conversationId", "conversation_id",
        "idempotencyKey", "idempotency_key", "pollIntervalMs", "poll_interval_ms", "pollTimeoutMs", "poll_timeout_ms", "kind",
        "content", "message", "instructions", "inputFiles"
    };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var agent in Pages(client, key, "agents", null, ct))
        {
            if (String(agent, "id") is not { Length: > 0 } id || !ValidId(id) || id.Contains('/')
                || String(agent, "archivedAt") is not null || !seen.Add(id)) continue;
            var name = String(agent, "name") ?? id;
            foreach (var (mode, title) in new[] { ("conversation", "Conversation"), ("task", "Task") })
                yield return new Model { Id = $"{id}/{mode}", Name = $"{name} {title}", OwnedBy = "AgentContainer", Type = "language",
                    Created = DateTimeOffset.TryParse(String(agent, "createdAt"), out var created) ? created.ToUnixTimeSeconds() : null,
                    Description = String(agent, "description"), Tags = ["agent", mode, "stateful", "tools"] };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseFailed failed) return failed.Response;
            if (part is ResponseIncompleteEvent incomplete) return incomplete.Response;
        }
        throw new JsonException("AgentContainer returned no terminal result.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model?.Split('/') is not [var agent, var mode] || mode is not ("conversation" or "task") || !ValidId(agent))
            throw new ProviderRequestException("Use an AgentContainer model in the form agent-id/conversation or agent-id/task.", 422);
        var conversation = mode == "conversation";
        var tool = conversation ? ConversationTool : TaskTool;
        var prefix = $"{Id}-{mode}-";
        var options = AgentWireMetadata.ScopedOptions(request, Id, OptionsReserved);
        var receipt = AgentWireMetadata.Receipt(request, Id, tool, prefix, "task_id");
        var taskId = Option(options, "task_id", "taskId", "conversation_id", "conversationId") ?? String(receipt, "task_id");
        if (taskId is not null && !ValidId(taskId)) throw new ProviderRequestException("Invalid AgentContainer task ID.", 422);
        var (prompt, attachments) = ReadTurn(request);
        if (!conversation && taskId is not null && attachments.Length > 0)
            throw new ProviderRequestException("AgentContainer cannot attach files when waking an existing task.", 422);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(Setting(options, 900_000, 900_000, "pollTimeoutMs", "poll_timeout_ms")));
        var work = timeout.Token;
        var waiting = conversation ? "awaiting_input" : "hibernating";
        if (taskId is not null)
        {
            var existing = Unwrap(await Send(client, key, HttpMethod.Get, $"tasks/{Escape(taskId)}", null, null, work));
            if (String(existing, "agentId") != agent || String(existing, "mode") != (conversation ? "conversation" : "autonomous")
                || Status(existing) != waiting)
                throw new ProviderRequestException("AgentContainer task does not match this agent, mode, or continuation state.", 422);
        }

        var body = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in options)
            if (!RequestControls.Contains(name)) body[name] = value;
        if (taskId is null)
        {
            NativeMediaOptions.Set(body, "instructions", conversation ? Option(options, "instructions") ?? request.Instructions ?? prompt : prompt);
            if (conversation) NativeMediaOptions.Set(body, "message", prompt);
            else body.Remove("titleSource");
        }
        else if (conversation) NativeMediaOptions.Set(body, "content", prompt);
        else { NativeMediaOptions.Set(body, "kind", "message"); NativeMediaOptions.Set(body, "message", prompt); }
        if (taskId is null || conversation)
            await AddFilesAsync(client, key, options, body, attachments, work);

        var path = taskId is null ? $"agents/{Escape(agent)}/{(conversation ? "conversations" : "tasks")}" : conversation
            ? $"conversations/{Escape(taskId)}/messages" : $"tasks/{Escape(taskId)}/wake";
        var idem = Option(options, "idempotencyKey", "idempotency_key") ?? Guid.NewGuid().ToString("N");
        if (!ValidId(idem)) throw new ProviderRequestException("Invalid AgentContainer idempotency key.", 422);
        var command = await Send(client, key, HttpMethod.Post, path, body, idem, work);
        var task = Unwrap(command);
        var returnedId = String(task, "id") ?? taskId;
        if (returnedId is null || !ValidId(returnedId) || taskId is not null && returnedId != taskId)
            throw new JsonException("AgentContainer returned an invalid task ID.");
        var turn = Number(Property(command, "message"), "turnNumber") ?? Number(task, "turnNumber");
        var wire = new AgentResponses(request.Model, Id);
        yield return wire.Created();
        if (taskId is null)
            foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, prefix + returnedId, tool,
                Safe(Element(new { task_id = returnedId, conversation_id = conversation ? returnedId : null, agent_id = agent, mode, task }), key))))
                yield return part;

        var interval = Setting(options, 750, 30_000, "pollIntervalMs", "poll_interval_ms");
        while (Status(task) != waiting && !Terminal(Status(task)))
        {
            task = Unwrap(await Send(client, key, HttpMethod.Get, $"tasks/{Escape(returnedId)}", null, null, work));
            if (Status(task) != waiting && !Terminal(Status(task))) await Task.Delay(interval, work);
        }

        var activities = new List<JsonElement>();
        var messages = new List<JsonElement>();
        if (conversation)
        {
            var turnQuery = turn is null ? "order=asc" : $"order=asc&fromTurn={turn}&toTurn={turn}";
            await foreach (var activity in Pages(client, key, $"conversations/{Escape(returnedId)}/activities", turnQuery, work))
            {
                var raw = Safe(activity, key);
                activities.Add(raw);
                var name = string.Concat((String(raw, "toolKey") ?? "agentcontainer_tool").Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_'));
                foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"{Id}-activity-{activities.Count}", name, raw,
                    Property(raw, "input") is { ValueKind: not JsonValueKind.Undefined } input ? input : null, Status(raw) == "failed"))) yield return part;
            }
            await foreach (var message in Pages(client, key, $"conversations/{Escape(returnedId)}/messages", "order=asc", work))
            {
                if (turn is not null && Number(message, "turnNumber") != turn) continue;
                var raw = Safe(message, key);
                messages.Add(raw);
                if (String(raw, "role") == "assistant" && String(raw, "content") is { Length: > 0 } text)
                    foreach (var part in wire.Text(text)) yield return part;
            }
        }
        else if (String(Safe(task, key), "result") is { Length: > 0 } text)
            foreach (var part in wire.Text(text)) yield return part;

        var fileIndex = 0;
        await foreach (var file in OutputFilesAsync(client, key, returnedId, work))
            foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"{Id}-file-{++fileIndex}", "agentcontainer_output_file", file)))
                yield return part;

        var metadata = new { task_id = returnedId, conversation_id = conversation ? returnedId : null, agent_id = agent, mode,
            status = Status(task), turn_number = turn, task = Safe(task, key), command = Safe(command, key), messages, activities };
        var tokens = Property(task, "tokenUsage");
        var inputTokens = Number(tokens, "input_tokens") ?? Number(tokens, "inputTokens");
        var outputTokens = Number(tokens, "output_tokens") ?? Number(tokens, "outputTokens");
        var usage = inputTokens is null && outputTokens is null ? null : new ResponseUsage
        { InputTokens = inputTokens ?? 0, OutputTokens = outputTokens ?? 0,
            TotalTokens = (int)Math.Clamp((long)(inputTokens ?? 0) + (outputTokens ?? 0), 0L, int.MaxValue) };
        yield return Status(task) switch
        {
            "failed" or "expired" => wire.Failed(metadata, String(Safe(task, key), "error") ?? "AgentContainer task failed.", usage),
            "cancelled" => wire.Incomplete(wire.Result("incomplete", metadata, usage)),
            _ => wire.Finished(metadata, usage)
        };
    }

    private static (string, (string? Name, string Location)[]) ReadTurn(ResponseRequest request)
    {
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } raw ? raw.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("none" or "auto"))
            throw new ProviderRequestException("AgentContainer executes its configured tools, not client tools.", 422);
        var latest = request.Input?.Items?.LastOrDefault();
        if (latest is not null && latest is not ResponseInputMessage { Role: ResponseRole.User })
            throw new ProviderRequestException("AgentContainer requires a new user turn.", 422);
        var message = latest as ResponseInputMessage;
        var parts = message?.Content.Parts ?? [];
        var files = new List<(string?, string)>();
        foreach (var part in parts)
            switch (part)
            {
                case InputTextPart: break;
                case InputFilePart file when (file.FileUrl ?? file.FileData) is { Length: > 0 } location: files.Add((file.Filename, location)); break;
                case InputImagePart image when image.ImageUrl is { Length: > 0 } url: files.Add((null, url)); break;
                default: throw new ProviderRequestException("AgentContainer accepts text and file attachments with inline data or HTTPS URLs.", 422);
            }
        var prompt = message?.Content.Text ?? request.Input?.Text ?? string.Join('\n', parts.OfType<InputTextPart>().Select(p => p.Text));
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("AgentContainer requires a non-empty user prompt.", 422);
        return (prompt, files.ToArray());
    }

    private static async IAsyncEnumerable<JsonElement> Pages(HttpClient client, string key, string path, string? query,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var next = "";
        do
        {
            var root = await Send(client, key, HttpMethod.Get, $"{path}?limit=100{(query is null ? "" : "&" + query)}{next}", null, null, ct);
            foreach (var row in Array(Property(root, "data"))) yield return row;
            var page = Property(root, "pageInfo");
            if (Property(page, "hasMore").ValueKind != JsonValueKind.True || String(page, "nextCursor") is not { Length: > 0 } cursor) yield break;
            if (!cursors.Add(cursor) || cursors.Count >= 100) throw new JsonException("Invalid AgentContainer pagination.");
            next = "&cursor=" + Escape(cursor);
        } while (true);
    }

    private static async Task<JsonElement> Send(HttpClient client, string key, HttpMethod method, string path, object? body, string? idem, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body, options: Json) };
        request.Headers.Authorization = new("Bearer", key);
        if (idem is not null) request.Headers.Add("Idempotency-Key", idem);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
    }

    private static JsonElement Unwrap(JsonElement raw) => Property(raw, "task") is { ValueKind: JsonValueKind.Object } task ? task : raw;
    private static string? Status(JsonElement raw) => String(raw, "status")?.ToLowerInvariant();
    private static bool Terminal(string? status) => status is "completed" or "succeeded" or "failed" or "cancelled" or "expired";
    private static int? Number(JsonElement raw, string name) => Property(raw, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) ? n : null;
    private static bool ValidId(string value) => value.Length is > 0 and <= 256 && value is not ("." or "..") && !value.Any(char.IsControl);
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string? Option(Dictionary<string, JsonElement> options, params string[] names) => names.Select(name => options.GetValueOrDefault(name))
        .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
    private static int Setting(Dictionary<string, JsonElement> options, int fallback, int max, params string[] names) => names
        .Select(name => options.GetValueOrDefault(name)).Where(value => value.ValueKind == JsonValueKind.Number)
        .Select(value => value.TryGetInt32(out var n) && n > 0 ? (int?)Math.Min(n, max) : null).FirstOrDefault(x => x is not null) ?? fallback;
    private static JsonElement Safe(JsonElement raw, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(raw), key);
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
}
