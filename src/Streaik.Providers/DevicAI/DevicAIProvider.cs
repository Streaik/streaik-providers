using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.DevicAI;

public static class DevicAIProviderRegistration
{
    public static IServiceCollection AddDevicAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DevicAIProvider.Id, "https://api.devic.ai/v1/");
        return services.AddProvider<DevicAIProvider>(DevicAIProvider.Id);
    }
}

internal sealed partial class DevicAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "devicai";
    internal const string ThreadReceipt = "create_devicai_thread";
    internal const string ChatReceipt = "create_devicai_chat";
    internal const string ReceiptPrefix = "devicai-receipt-";
    internal const string ApprovalName = "approve_devicai_thread";
    internal const string ApprovalPrefix = "devicai-approve-thread-";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var client = clients.CreateClient(Id);
        var offset = 0;
        for (var page = 0; page < 100; page++)
        {
            var raw = await SendAsync(client, key, $"agents?offset={offset}&limit=100", null, null, ct);
            var rows = MediaHttp.Array(Property(raw, "agents")).ToArray();
            foreach (var item in rows)
            {
                if (True(item, "archived") || True(item, "disabled") || (String(item, "_id") ?? String(item, "id")) is not { } agent
                    || !ValidId(agent) || !seen.Add(agent)) continue;
                var creation = Property(item, "creationTimestampMs");
                yield return new() { Id = $"agents/{agent}", Name = String(item, "name") ?? agent, Description = String(item, "description"),
                    OwnedBy = "DevicAI", Type = "language", Tags = ["agent"], ContextWindow = Int(item, "maxExecutionInputTokens"),
                    Created = creation.ValueKind == JsonValueKind.Number && creation.TryGetInt64(out var time) ? time / 1000 : null };
            }
            if (!True(raw, "hasMore")) break;
            if (rows.Length == 0 || page == 99) throw new JsonException("DevicAI agent pagination did not complete.");
            offset += rows.Length;
        }

        var assistants = await SendAsync(client, key, "assistants", null, null, ct);
        foreach (var item in MediaHttp.Array(assistants))
            if (String(item, "identifier") is { } assistant && ValidId(assistant))
                yield return new() { Id = $"assistants/{assistant}", Name = String(item, "name") ?? assistant,
                    Description = String(item, "description"), OwnedBy = "DevicAI", Type = "language", Tags = ["agent"],
                    Created = DateTimeOffset.TryParse(String(item, "createdAt"), out var time) ? time.ToUnixTimeSeconds() : null };
        yield return new() { Id = "whisper", Name = "DevicAI Whisper", Description = "Transcription with reusable transcript IDs.", OwnedBy = "DevicAI", Type = "transcription" };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in ExecuteAsync(request, headers, false, ct))
            switch (part)
            {
                case ResponseCompleted completed: return completed.Response;
                case ResponseFailed failed: return failed.Response;
                case ResponseIncompleteEvent incomplete: return incomplete.Response;
            }
        throw new EndOfStreamException("DevicAI ended before its turn completed.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ExecuteAsync(request, headers, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> ExecuteAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, bool stream,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model?.Split('/') is not [var kind, var target] || kind is not ("agents" or "assistants") || !ValidId(target))
            throw new ProviderRequestException("DevicAI expects agents/{id} or assistants/{identifier} for conversation.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Set("stream", "providerMetadata"));
        var body = options.Remove("body", out var native) ? Object(native, "body") : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in options) body.TryAdd(pair.Key, pair.Value);
        Aliases(body, ("threadId", "thread_id"), ("chatUid", "chat_uid"), ("approvalStatus", "approval_status"), ("approvalComment", "approval_comment"),
            ("tenantId", "tenant_id"), ("subtenantId", "subtenant_id"), ("userName", "user_name"), ("enabledTools", "enabled_tools"),
            ("disabledIntegrations", "disabled_integrations"), ("transcriptId", "transcript_id"), ("skipSummarization", "skip_summarization"),
            ("pollTimeoutMs", "poll_timeout_ms"), ("pollIntervalMs", "poll_interval_ms"));
        var timeout = Milliseconds(body, "pollTimeoutMs", 900_000, 100, 900_000);
        var interval = Milliseconds(body, "pollIntervalMs", 500, 50, 30_000);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var output = new AgentResponses(request.Model, Id);
        var items = request.Input?.Items ?? [];
        var agent = kind == "agents";
        var receiptName = agent ? ThreadReceipt : ChatReceipt;
        var field = agent ? "threadId" : "chatUid";
        var explicitId = TakeString(body, field);
        var replayedId = ReplayedSession(items, request.Model, receiptName, field);
        if (explicitId is not null && replayedId is not null && explicitId != replayedId)
            throw new ProviderRequestException("DevicAI session ID conflicts with the replay receipt.");
        var session = explicitId ?? replayedId;
        if (session is not null && !ValidId(session)) throw new ProviderRequestException("Invalid DevicAI session ID.");
        var turn = new Turn(client, key, headers, deadline.Token, interval, target, request.Model, session, body, output);
        yield return output.Created();
        var operation = agent ? AgentAsync(turn, request) : AssistantAsync(turn, request, stream);
        await foreach (var part in operation) yield return part;
    }

    private sealed record Turn(HttpClient Client, string Key, IReadOnlyDictionary<string, string> Headers, CancellationToken Token,
        TimeSpan Interval, string Target, string Model, string? Session, Dictionary<string, JsonElement> Body, AgentResponses Output)
    {
        internal Task<JsonElement> Send(string path, object? body = null) => SendAsync(Client, Key, path, body, Headers, Token);
        internal JsonElement Safe(JsonElement raw, params string[] assets) => NativeMediaOptions.SafeMediaResult(raw, Key, assets);
    }

    private async IAsyncEnumerable<ResponseStreamPart> AgentAsync(Turn turn, ResponseRequest request)
    {
        if (request.Tools?.Count > 0) throw new ProviderRequestException("DevicAI agent threads use their configured tools.", 422);
        var messages = Conversation(request);
        if (messages.Any(message => (message.Content.Parts ?? []).Any(part => part is InputFilePart or InputImagePart)))
            throw new ProviderRequestException("DevicAI supports attachments on assistant chats, not agent threads.", 422);
        var session = turn.Session;
        var previous = 0;
        var approval = TakeString(turn.Body, "approvalStatus")?.ToUpperInvariant();
        var comment = TakeString(turn.Body, "approvalComment") ?? TakeString(turn.Body, "comment");
        var reply = (request.Input?.Items ?? []).LastOrDefault() as ResponseMcpApprovalResponseItem;
        if (reply is not null)
        {
            if (session is null || reply.ApprovalRequestId != ApprovalId(session) || reply.Approve is not { } accepted)
                throw new ProviderRequestException("DevicAI approval must match the current thread.");
            var selected = accepted ? "APPROVED" : "REJECTED";
            if (approval is not null && approval != selected) throw new ProviderRequestException("Conflicting DevicAI approvals.");
            approval = selected;
        }
        if (approval is not (null or "APPROVED" or "REJECTED") || approval is not null && session is null)
            throw new ProviderRequestException("DevicAI approval requires an existing thread and APPROVED or REJECTED.");

        JsonElement command;
        JsonElement thread;
        if (session is null)
        {
            var input = messages.Select(message => new { role = Role(message), content = Text(message) }).ToList();
            if (request.Instructions is { Length: > 0 } instructions) input.Insert(0, new { role = "system", content = instructions });
            if (input.Count == 0 && request.Input?.Text is { } text) input.Add(new { role = "user", content = text });
            if (input.Count == 0 && !turn.Body.ContainsKey("messages")) throw new ProviderRequestException("DevicAI requires thread messages.");
            if (input.Count > 0) NativeMediaOptions.Set(turn.Body, "messages", input);
            turn.Body.TryAdd("async", Element(false));
            command = thread = await turn.Send($"agents/{Escape(turn.Target)}/threads", turn.Body);
            session = WireId(thread, "id");
        }
        else
        {
            var path = ThreadPath(session);
            thread = await turn.Send(path);
            VerifyThread(thread, session, turn.Target);
            previous = MediaHttp.Array(Property(thread, "messages")).Count();
            if (approval is not null)
            {
                if (Status(thread) != "awaiting_approval") throw new ProviderRequestException("DevicAI thread is not waiting for approval.", 409);
                NativeMediaOptions.Set(turn.Body, "status", approval);
                if (comment is not null) NativeMediaOptions.Set(turn.Body, "comment", comment);
                command = await turn.Send(path + "/approval", turn.Body);
            }
            else if (Status(thread) is "awaiting_approval" or "running") command = thread;
            else
            {
                SetMessage(turn.Body, Latest(request));
                command = await turn.Send(path + "/messages", turn.Body);
            }
            thread = String(command, "status") is not null && String(command, "id") is not null ? command : await turn.Send(path);
        }

        var identity = new { model = turn.Model, agentId = turn.Target, threadId = session };
        foreach (var part in turn.Output.Tool(Receipt(ThreadReceipt, session, identity))) yield return part;
        while (Status(thread) == "running")
        {
            VerifyThread(thread, session, turn.Target);
            await Task.Delay(turn.Interval, turn.Token);
            thread = await turn.Send(ThreadPath(session));
        }
        VerifyThread(thread, session, turn.Target);
        var safe = turn.Safe(thread);
        foreach (var message in MediaHttp.Array(Property(safe, "messages")).Skip(previous))
        {
            var role = String(message, "role");
            if (role == "assistant" && String(message, "content") is { Length: > 0 } text)
                foreach (var part in turn.Output.Text(text)) yield return part;
            else if (role == "tool")
                foreach (var part in turn.Output.Tool(NativeTool(String(message, "tool_call_id") ?? Guid.NewGuid().ToString("N"),
                    String(message, "name") ?? "devicai_agent_tool", Element(new { }), message))) yield return part;
        }
        var metadata = new { threadId = session, agentId = turn.Target, status = String(safe, "status"), thread = safe, command = turn.Safe(command) };
        if (Status(thread) == "awaiting_approval")
        {
            foreach (var part in turn.Output.Approval(new() { Id = ApprovalId(session), ServerLabel = Id, Name = ApprovalName,
                Arguments = Element(identity).GetRawText() })) yield return part;
            // The turn is complete at the approval boundary. The gateway signs existing MCP approval items.
            yield return turn.Output.Finished(metadata);
        }
        else if (Status(thread) is "failed" or "error" or "cancelled" or "canceled" or "rejected")
            yield return turn.Output.Failed(metadata, "DevicAI agent thread failed or was rejected.");
        else if (Status(thread) is "" || String(thread, "status") is null) throw new JsonException("DevicAI returned no thread status.");
        else yield return turn.Output.Finished(metadata);
    }

    private static string? ReplayedSession(IEnumerable<ResponseInputItem> items, string model, string receiptName, string field)
    {
        foreach (var item in items.Reverse())
        {
            object? output = item switch
            {
                ResponseMcpCallItem { ServerLabel: Id, Output: { } result } call when call.Name == receiptName => result,
                ResponseFunctionCallOutputItem { CallId: { } callId, Output: { } result } when callId.StartsWith(ReceiptPrefix + receiptName + "-", StringComparison.Ordinal) => result,
                _ => null
            };
            if (output is null) continue;
            var element = Element(output);
            var data = element.ValueKind == JsonValueKind.String ? Parse(element.GetString()!) : element;
            if (Property(data, "structuredContent") is { ValueKind: JsonValueKind.Object } structured) data = structured;
            if (String(data, "model") is { } saved && saved != model && saved != Id + "/" + model)
                throw new ProviderRequestException("DevicAI replay belongs to a different model.");
            if (String(data, field) is { } id) return id;
        }
        return null;
    }

    private static ResponseMcpCallItem Receipt(string name, string session, object identity)
        => NativeTool(ReceiptPrefix + name + "-" + session, name, Element(identity), Element(identity));
    private static ResponseMcpCallItem NativeTool(string id, string name, JsonElement arguments, JsonElement result)
        => new() { Id = id, ServerLabel = Id, Name = name, Status = "completed", Arguments = arguments.GetRawText(), Output = result };

    private static List<ResponseInputMessage> Conversation(ResponseRequest request) => (request.Input?.Items ?? []).OfType<ResponseInputMessage>().ToList();
    private static string Role(ResponseInputMessage message) => message.Role.ToString().ToLowerInvariant() switch { "developer" => "system", var role => role };
    private static string Text(ResponseInputMessage message) => message.Content.Text ?? string.Join('\n', (message.Content.Parts ?? []).Select(part => part switch
        { InputTextPart text => text.Text, OutputTextPart text => text.Text, _ => null }).OfType<string>());
    private static string? Latest(ResponseRequest request) => request.Input?.Text ?? (Conversation(request).LastOrDefault(m => m.Role == ResponseRole.User) is { } user ? Text(user) : null);
    private static void SetMessage(Dictionary<string, JsonElement> body, string? message)
    {
        if (message is { Length: > 0 }) NativeMediaOptions.Set(body, "message", message);
        else if (!body.ContainsKey("message") && !body.ContainsKey("transcriptId") && !body.ContainsKey("files") && !body.ContainsKey("images"))
            throw new ProviderRequestException("DevicAI requires a user message, transcript or attachment.");
    }

    private static string ThreadPath(string id) => "agents/threads/" + Escape(id);
    private static string ApprovalId(string thread) => ApprovalPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(thread)));
    private static void VerifyThread(JsonElement thread, string session, string target)
    {
        if (WireId(thread, "id") != session || String(thread, "agentId") is { } owner && owner != target)
            throw new ProviderRequestException("DevicAI thread does not belong to the selected agent.");
    }
    private static bool ValidId(string value) => value is { Length: > 0 and <= 256 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && value is not ("." or "..");
    private static string WireId(JsonElement body, string field) => String(body, field) is { } value && ValidId(value) ? value : throw new JsonException($"DevicAI did not return a valid {field}.");
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string? Status(JsonElement raw) => String(raw, "status")?.ToLowerInvariant();
    private static bool True(JsonElement raw, string name) => Property(raw, name).ValueKind == JsonValueKind.True;
    private static int? Int(JsonElement raw, string name) => Property(raw, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
    private static HashSet<string> Set(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static JsonElement Parse(string data) { try { return JsonSerializer.Deserialize<JsonElement>(data, Json); } catch (JsonException) { return Element(data); } }
    private static Dictionary<string, JsonElement> Object(JsonElement raw, string name) => raw.ValueKind == JsonValueKind.Object
        ? raw.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal) : throw new ProviderRequestException($"DevicAI {name} must be an object.");
    private static string? TakeString(Dictionary<string, JsonElement> body, string field) => !body.Remove(field, out var value) || value.ValueKind == JsonValueKind.Null
        ? null : value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ProviderRequestException($"DevicAI {field} must be a string.");
    private static TimeSpan Milliseconds(Dictionary<string, JsonElement> body, string field, int fallback, int min, int max)
        => TimeSpan.FromMilliseconds(!body.Remove(field, out var value) ? fallback : value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var ms) && ms >= min && ms <= max ? ms : throw new ProviderRequestException($"DevicAI {field} must be between {min} and {max}."));
    private static void Aliases(Dictionary<string, JsonElement> values, params (string Name, string Alias)[] aliases)
    {
        foreach (var (name, alias) in aliases)
            if (values.Remove(alias, out var value)) values.TryAdd(name, value);
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, string key, string path, object? body, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        => await MediaHttp.JsonAsync<JsonElement>(client, body is null ? HttpMethod.Get : HttpMethod.Post, path,
            body is null ? null : JsonContent.Create(body, options: Json), "Bearer", key, headers ?? new Dictionary<string, string>(), ct);
}
