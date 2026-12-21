using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class DustRegistration
{
    public const string Id = "dust";
    public const string ReceiptPrefix = "dust-conversation-";
    public const string ReceiptTool = "create_dust_conversation";
    public const string ApprovalPrefix = "dust-approval-";

    public static IServiceCollection AddDust(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, Id, "https://dust.tt/");
        return services.AddProvider<DustProvider>(Id);
    }
}

internal sealed class DustProvider(IHttpClientFactory clients, IProviderCredentials credentials, IConfiguration configuration,
    IProviderRequestSettings? requestSettings = null)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    private const string Id = DustRegistration.Id;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "stream", "conversationId", "conversation_id", "workspaceId", "workspace_id", "agentId", "agent_id",
        "messageId", "lastEventId", "approval", "approvals", "message", "content", "mentions", "blocking", "skipToolsValidation"
    };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var workspace = requestSettings?.Require(Id, "WorkspaceId") ?? configuration["Providers:dust:WorkspaceId"] ?? configuration["DUST_WORKSPACE_ID"];
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(workspace)) yield break;
        using var client = clients.CreateClient(Id);
        var list = await SendAsync(client, key, HttpMethod.Get, $"w/{Segment(workspace)}/assistant/agent_configurations?view=all", null, ct);
        if (Property(list, "agentConfigurations") is not { ValueKind: JsonValueKind.Array } agents) throw new JsonException("Missing Dust agent configurations.");
        foreach (var agent in agents.EnumerateArray())
            if (String(agent, "sId") is { } id && IsSegment(id) && String(agent, "status") is null or "active")
                yield return new() { Id = $"{workspace}/{id}", Name = String(agent, "name") ?? id, Type = "language", OwnedBy = Id,
                    Description = String(agent, "description"), Tags = ["agent", "conversation", "tools"] };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ResponseResult? result = null;
        await foreach (var _ in RunAsync(request, response => result = response, ct)) { }
        return result!;
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, _ => { }, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, Action<ResponseResult> done, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model?.Split('/') is not [var workspace, var agent]) throw new ProviderRequestException("Select a Dust workspace/agent model.");
        var path = $"w/{Segment(workspace)}/assistant/conversations";
        Segment(agent);
        var options = AgentResponses.Options(request, Id);
        var native = JsonSerializer.SerializeToElement(options, Json);
        var conversation = String(native, "conversationId") ?? String(native, "conversation_id");
        var previousCursor = String(native, "lastEventId");
        var previousMessage = String(native, "messageId");
        var items = request.Input?.Items ?? [];
        foreach (var input in items)
        {
            JsonElement receipt = input switch
            {
                ResponseFunctionCallOutputItem { CallId: { } id, Output: { } output } when id.StartsWith(DustRegistration.ReceiptPrefix, StringComparison.Ordinal)
                    => JsonSerializer.Deserialize<JsonElement>(output),
                ResponseMcpCallItem { Id: { } id, Name: DustRegistration.ReceiptTool, Output: { } output } when id.StartsWith(DustRegistration.ReceiptPrefix, StringComparison.Ordinal)
                    => output,
                _ => default
            };
            if (receipt.ValueKind == JsonValueKind.Undefined) continue;
            if (Property(receipt, "structuredContent") is { ValueKind: JsonValueKind.Object } content) receipt = content;
            if (String(receipt, "workspaceId") != workspace || String(receipt, "agentId") != agent
                || String(receipt, "conversationId") is not { } known || conversation is not null && conversation != known)
                throw new ProviderRequestException("Dust conversation history belongs to a different workspace, agent or conversation.");
            conversation = known;
            previousMessage = String(receipt, "streamMessageId") ?? String(receipt, "messageId") ?? previousMessage;
            previousCursor = String(receipt, "lastEventId") ?? previousCursor;
        }
        if (conversation is not null) Segment(conversation);
        var approvals = ReadApprovals(native, request, conversation).Take(33).ToList();
        if (approvals.Count > 32 || approvals.DistinctBy(a => (a.Conversation ?? conversation, a.Message, a.Action)).Count() != approvals.Count)
            throw new ProviderRequestException("Duplicate or excessive Dust approval decisions.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var turn = new AgentResponses($"{workspace}/{agent}", Id);
        var messages = new Dictionary<string, string?>();
        JsonElement submission = default;
        if (approvals.Count > 0)
        {
            if (conversation is null) throw new ProviderRequestException("Dust approvals require a conversation receipt or conversationId.");
            foreach (var approval in approvals)
            {
                var target = approval.Conversation ?? conversation;
                var parent = approval.StreamMessage ?? previousMessage ?? (target == conversation ? approval.Message
                    : throw new ProviderRequestException("Dust child-agent approval requires the parent streamMessageId."));
                messages[Segment(parent)] = approval.Cursor ?? previousCursor;
                await ApproveAsync(client, key, $"{path}/{Segment(target)}/messages/{Segment(approval.Message)}/validate-action", approval, token);
            }
        }
        else
        {
            var prompt = AgentResponses.LatestText(request);
            if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Dust requires a user message.");
            if (conversation is null && items.OfType<ResponseInputMessage>().Any(m => m.Role == ResponseRole.Assistant))
                throw new ProviderRequestException("Dust history requires a conversation receipt or conversationId.");
            var message = new JsonObject { ["content"] = prompt, ["mentions"] = new JsonArray(new JsonObject { ["configurationId"] = agent }),
                ["blocking"] = false, ["skipToolsValidation"] = false };
            var context = Copy(Property(native, "context").ValueKind == JsonValueKind.Undefined ? JsonSerializer.SerializeToElement(new { }) : Property(native, "context")) as JsonObject
                ?? throw new ProviderRequestException("Dust context must be an object.");
            context["username"] ??= "Streaik";
            context["timezone"] ??= "UTC";
            message["context"] = context;
            var passthrough = NativeMediaOptions.Read(Id, options, Reserved);
            passthrough.Remove("context");
            IEnumerable<JsonElement> agentMessages;
            if (conversation is null)
            {
                var create = ToObject(passthrough);
                if (create["spaceId"] is JsonValue space && space.TryGetValue<string>(out var spaceId)) Segment(spaceId);
                create["message"] = message;
                create["blocking"] = false;
                create["skipToolsValidation"] = false;
                submission = await SendAsync(client, key, HttpMethod.Post, path, create, token);
                var created = Property(submission, "conversation");
                conversation = Required(created, "sId");
                Segment(conversation);
                var row = Array(Property(created, "content")).LastOrDefault();
                agentMessages = Array(row).Where(m => String(m, "type") == "agent_message" || Property(m, "configuration").ValueKind == JsonValueKind.Object);
            }
            else
            {
                foreach (var (name, value) in passthrough) message[name] = Copy(value);
                submission = await SendAsync(client, key, HttpMethod.Post, $"{path}/{Segment(conversation)}/messages", message, token);
                agentMessages = Array(Property(submission, "agentMessages"));
            }
            foreach (var item in agentMessages.Where(m => String(Property(m, "configuration"), "sId") == agent)) messages[Segment(Required(item, "sId"))] = null;
            if (messages.Count == 0) throw new JsonException("Dust did not acknowledge a message from the selected agent.");
        }

        yield return turn.Created();
        var events = new List<JsonElement>();
        var eventSize = 0;
        var state = "completed";
        string? error = null;
        var waitingForApproval = false;
        var tracking = new Dictionary<string, object?> { ["workspaceId"] = workspace, ["agentId"] = agent, ["conversationId"] = conversation, ["events"] = events };
        if (submission.ValueKind != JsonValueKind.Undefined) tracking["submission"] = submission;
        foreach (var (message, initialCursor) in messages)
        {
            var cursor = initialCursor;
            var text = new StringBuilder();
            var reasoning = new StringBuilder();
            int? textIndex = null, reasoningIndex = null;
            var textId = $"dust-text-{message}";
            var reasoningId = $"dust-reasoning-{message}";
            var terminal = false;
            var pending = new HashSet<string>(StringComparer.Ordinal);
            var tools = new Dictionary<string, (int Index, ResponseMcpCallItem Call)>(StringComparer.Ordinal);
            tracking["streamMessageId"] = message;
            for (var attempt = 0; attempt < 8 && !terminal; attempt++)
            {
                var endpoint = $"{path}/{Segment(conversation!)}/messages/{message}/events" + (cursor is null ? "" : "?lastEventId=" + Uri.EscapeDataString(Cursor(cursor)));
                using var upstream = await OpenEventsAsync(client, key, endpoint, token);
                await using var stream = await upstream.Content.ReadAsStreamAsync(token);
                var reconnect = false;
                await foreach (var frame in SseParser.Create(stream).EnumerateAsync(token))
                {
                    if (frame.EventType is "done" or "connection_closed" || frame.Data == "[DONE]") { reconnect = true; break; }
                    if (string.IsNullOrWhiteSpace(frame.Data)) continue;
                    if ((eventSize += frame.Data.Length) > 4_000_000) throw new IOException("Dust event limit exceeded.");
                    var raw = NativeMediaOptions.SafeResult(JsonSerializer.Deserialize<JsonElement>(frame.Data), key);
                    cursor = String(raw, "eventId") ?? frame.EventId ?? cursor;
                    tracking["lastEventId"] = cursor;
                    var data = Property(raw, "data") is { ValueKind: JsonValueKind.Object } nested ? nested : raw;
                    var type = String(data, "type") ?? frame.EventType;
                    if (type is "dust_connection_done" or "connection_closed") { reconnect = true; break; }
                    events.Add(raw);
                    if (type != "tool_approve_execution" && (String(data, "configurationId") is { } source && source != agent
                        || String(data, "messageId") is { } eventMessage && eventMessage != message
                        || String(data, "conversationId") is { } eventConversation && eventConversation != conversation))
                        throw new JsonException("Dust event does not match the requested turn.");

                    if (type == "generation_tokens" && String(data, "text") is { Length: > 0 } delta)
                    {
                        if (String(data, "classification") == "tokens")
                        {
                            if (textIndex is null) { textIndex = turn.NextIndex; foreach (var part in turn.StartText(textId)) yield return part; }
                            text.Append(delta);
                            yield return turn.TextDelta(textIndex.Value, delta, textId);
                        }
                        else if (String(data, "classification") == "chain_of_thought")
                        {
                            if (reasoningIndex is null) { reasoningIndex = turn.NextIndex; yield return turn.StartReasoning(reasoningId); }
                            reasoning.Append(delta);
                            yield return turn.ReasoningDelta(reasoningIndex.Value, delta, reasoningId);
                        }
                    }
                    else if (type is "tool_call_started" or "tool_params" or "agent_action_success" or "tool_error")
                    {
                        var action = Property(data, "action") is { ValueKind: JsonValueKind.Object } detail ? detail : data;
                        var toolId = String(action, "functionCallId") ?? String(action, "toolCallId") ?? String(action, "sId") ?? String(data, "actionId");
                        if (toolId is null) continue;
                        var name = String(action, "toolName") ?? String(action, "functionCallName") ?? "dust_tool";
                        var parameters = Property(action, "params");
                        if (!tools.TryGetValue(toolId, out var slot))
                        {
                            var call = new ResponseMcpCallItem { Id = $"dust-tool-{message}-{toolId}", Name = name, ServerLabel = Id, Status = "in_progress",
                                Arguments = parameters.ValueKind == JsonValueKind.Undefined ? "{}" : parameters.GetRawText() };
                            slot = (turn.NextIndex, call);
                            tools[toolId] = slot;
                            yield return turn.StartTool(call);
                        }
                        else if (parameters.ValueKind != JsonValueKind.Undefined) slot.Call.Arguments = parameters.GetRawText();
                        if (type == "agent_action_success" || type == "tool_error")
                        {
                            var output = Property(action, "output");
                            slot.Call.Output = output.ValueKind == JsonValueKind.Undefined ? action : output;
                            slot.Call.Status = type == "tool_error" ? "failed" : "completed";
                            yield return turn.EndTool(slot.Index, slot.Call);
                            if (String(action, "sId") is { } actionId) pending.Remove(actionId);
                        }
                    }
                    else if (type == "tool_approve_execution")
                    {
                        var action = Segment(Required(data, "actionId"));
                        var target = Segment(String(data, "conversationId") ?? conversation!);
                        var targetMessage = Segment(String(data, "messageId") ?? message);
                        if (approvals.Any(a => a.Action == action && a.Message == targetMessage && (a.Conversation ?? conversation) == target)) continue;
                        if (pending.Add(action))
                        {
                            var review = new ResponseMcpApprovalRequestItem { Id = $"{DustRegistration.ApprovalPrefix}{target}:{targetMessage}:{action}", ServerLabel = Id,
                                Name = String(Property(data, "metadata"), "toolName") ?? "dust_tool",
                                Arguments = JsonSerializer.Serialize(new { conversationId = target, messageId = targetMessage, actionId = action, streamMessageId = message, lastEventId = cursor, parentConversationId = conversation }, Json) };
                            foreach (var part in turn.Approval(review)) yield return part;
                            waitingForApproval = true;
                        }
                        if (Property(data, "isLastBlockingEventForStep").ValueKind == JsonValueKind.True) { terminal = true; state = "incomplete"; break; }
                    }
                    else if (type is "agent_error" or "user_message_error" or "agent_generation_cancelled")
                    {
                        error = String(Property(data, "error"), "message") ?? "Dust ended the agent turn without success.";
                        terminal = true; state = "failed"; break;
                    }
                    else if (type is "agent_message_success" or "agent_message_gracefully_stopped" or "agent_message_done")
                    {
                        var final = Property(data, "message");
                        if (type == "agent_message_done")
                        {
                            var current = await SendAsync(client, key, HttpMethod.Get, $"{path}/{conversation}", null, token);
                            final = Array(Property(Property(current, "conversation"), "content")).SelectMany(Array).LastOrDefault(m => String(m, "sId") == message);
                            if (String(final, "status") != "succeeded") throw new IOException("Dust did not confirm successful completion.");
                        }
                        tracking["message"] = final.ValueKind == JsonValueKind.Undefined ? data : final;
                        foreach (var action in Array(Property(final, "actions")))
                        {
                            var nativeId = String(action, "functionCallId") ?? String(action, "sId");
                            if (nativeId is null) continue;
                            var output = Property(action, "output");
                            if (output.ValueKind == JsonValueKind.Undefined && String(action, "status") != "failed") continue;
                            if (tools.TryGetValue(nativeId, out var prior) && prior.Call.Status != "in_progress") continue;
                            var args = Property(action, "params");
                            var item = new ResponseMcpCallItem { Id = $"dust-tool-{message}-{nativeId}", Name = String(action, "toolName") ?? "dust_tool", ServerLabel = Id,
                                Arguments = args.ValueKind == JsonValueKind.Undefined ? "{}" : args.GetRawText(),
                                Output = output.ValueKind == JsonValueKind.Undefined ? action : output, Status = String(action, "status") == "failed" ? "failed" : "completed" };
                            if (tools.TryGetValue(nativeId, out prior)) yield return turn.EndTool(prior.Index, item);
                            else foreach (var part in turn.Tool(item)) yield return part;
                        }
                        if (String(final, "content") is { } answer && answer.StartsWith(text.ToString(), StringComparison.Ordinal) && answer.Length > text.Length)
                        {
                            if (textIndex is null) { textIndex = turn.NextIndex; foreach (var part in turn.StartText(textId)) yield return part; }
                            yield return turn.TextDelta(textIndex.Value, answer[text.Length..], textId);
                            text.Clear().Append(answer);
                        }
                        if (String(final, "chainOfThought") is { } thought && thought.StartsWith(reasoning.ToString(), StringComparison.Ordinal) && thought.Length > reasoning.Length)
                        {
                            if (reasoningIndex is null) { reasoningIndex = turn.NextIndex; yield return turn.StartReasoning(reasoningId); }
                            yield return turn.ReasoningDelta(reasoningIndex.Value, thought[reasoning.Length..], reasoningId);
                            reasoning.Clear().Append(thought);
                        }
                        terminal = true;
                        if (pending.Count > 0) state = "incomplete";
                        break;
                    }
                    else if (type is "tool_personal_auth_required" or "tool_file_auth_required" or "tool_ask_user_question")
                    { terminal = true; state = "incomplete"; break; }
                }
                if (!terminal && pending.Count > 0) { terminal = true; state = "incomplete"; }
                if (!terminal && (!reconnect || cursor is null)) throw new IOException("Dust SSE ended before a terminal agent event.");
                if (!terminal) await Task.Delay(TimeSpan.FromMilliseconds(250), token);
            }
            if (!terminal) throw new IOException("Dust SSE reconnect limit exceeded.");
            if (reasoningIndex is { } ri) foreach (var part in turn.EndReasoning(ri, reasoning.ToString(), reasoningId)) yield return part;
            if (textIndex is { } ti) foreach (var part in turn.EndText(ti, text.ToString(), itemId: textId)) yield return part;
            if (state != "completed") break;
        }
        var finalReceipt = JsonSerializer.SerializeToElement(new { workspaceId = workspace, agentId = agent, conversationId = conversation,
            streamMessageId = tracking.GetValueOrDefault("streamMessageId"), lastEventId = tracking.GetValueOrDefault("lastEventId") }, Json);
        foreach (var part in turn.Tool(new ResponseMcpCallItem { Id = $"{DustRegistration.ReceiptPrefix}{conversation}-{Guid.NewGuid():N}", ServerLabel = Id,
            Name = DustRegistration.ReceiptTool, Status = "completed", Arguments = "{}", Output = JsonSerializer.SerializeToElement(new { structuredContent = finalReceipt }, Json) })) yield return part;
        if (state == "incomplete" && waitingForApproval)
        {
            // The Responses turn ended successfully with an approval request; the Dust run itself is still paused.
            tracking["status"] = "waiting_approval";
            state = "completed";
        }
        var result = turn.Result(state, tracking);
        if (state == "failed") result.Error = new() { Code = "dust_turn_failed", Message = error };
        done(result);
        yield return state switch { "completed" => turn.Finished(tracking), "incomplete" => turn.Incomplete(result), _ => turn.Failed(result) };
    }

    private sealed record Decision(string Message, string Action, bool Approved, string? Conversation, string? StreamMessage, string? Cursor);

    private static IEnumerable<Decision> ReadApprovals(JsonElement native, ResponseRequest request, string? parent)
    {
        var items = request.Input?.Items ?? [];
        foreach (var reply in items.OfType<ResponseMcpApprovalResponseItem>())
        {
            var original = items.OfType<ResponseMcpApprovalRequestItem>().LastOrDefault(p => p.Id == reply.ApprovalRequestId && p.ServerLabel == Id);
            if (original?.Arguments is not { } arguments || reply.Approve is not { } approved
                || reply.ApprovalRequestId?.StartsWith(DustRegistration.ApprovalPrefix, StringComparison.Ordinal) != true)
                throw new ProviderRequestException("Dust requires its original approval request and an explicit decision.");
            var review = JsonSerializer.Deserialize<JsonElement>(arguments);
            var target = Required(review, "conversationId");
            var message = Required(review, "messageId");
            var action = Required(review, "actionId");
            if (reply.ApprovalRequestId != $"{DustRegistration.ApprovalPrefix}{target}:{message}:{action}" || String(review, "parentConversationId") != parent)
                throw new ProviderRequestException("Dust approval identity does not match the decision.");
            yield return new(message, action, approved, target, String(review, "streamMessageId"), String(review, "lastEventId"));
        }
        var approvals = Array(Property(native, "approvals"));
        if (Property(native, "approval") is { ValueKind: JsonValueKind.Object } single) approvals = approvals.Append(single);
        foreach (var approval in approvals)
        {
            var decision = Property(approval, "approved");
            var approved = decision.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false,
                JsonValueKind.String when decision.GetString() == "approved" => true, JsonValueKind.String when decision.GetString() == "rejected" => false,
                _ => throw new ProviderRequestException("Dust approval requires an explicit approved or rejected decision.") };
            yield return new(Required(approval, "messageId"), Required(approval, "actionId"), approved,
                String(approval, "conversationId"), String(approval, "streamMessageId"), String(approval, "lastEventId"));
        }
    }

    private static async Task ApproveAsync(HttpClient client, string key, string path, Decision review, CancellationToken ct)
    {
        Segment(review.Action);
        using var request = Message(key, HttpMethod.Post, "api/v1/" + path, new { actionId = review.Action, approved = review.Approved });
        using var response = await client.SendAsync(request, ct);
        JsonElement result;
        if (response.StatusCode == HttpStatusCode.BadRequest && await ExpectsApprovalEnumAsync(response, ct))
            result = await SendAsync(client, key, HttpMethod.Post, path, new { actionId = review.Action, approved = review.Approved ? "approved" : "rejected" }, ct);
        else
        {
            await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
            result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        }
        if (Property(result, "success").ValueKind != JsonValueKind.True) throw new IOException("Dust did not confirm the approval decision.");
    }

    private static async Task<bool> ExpectsApprovalEnumAsync(HttpResponseMessage response, CancellationToken ct)
    {
        // Only retry a request that the documented enum validator rejected before executing the action.
        try
        {
            var raw = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(ct));
            var error = Property(raw, "error");
            return String(error, "type") == "invalid_request_error" && String(error, "message") is { } message
                && message.StartsWith("Invalid request body:", StringComparison.Ordinal) && message.Contains("approved", StringComparison.Ordinal)
                && message.Contains("rejected", StringComparison.Ordinal) && message.Contains("always_approved", StringComparison.Ordinal);
        }
        catch (JsonException) { return false; }
    }

    private static async Task<HttpResponseMessage> OpenEventsAsync(HttpClient client, string key, string path, CancellationToken ct)
    {
        using var request = Message(key, HttpMethod.Get, "api/v1/" + path, null);
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.TemporaryRedirect)
        {
            using (response)
            {
                var expected = new Uri(client.BaseAddress!, "api/sse/v1/" + path);
                if (response.Headers.Location is not { } target || new Uri(client.BaseAddress!, target) != expected)
                    throw new IOException("Dust returned an unexpected event redirect.");
                using var redirected = Message(key, HttpMethod.Get, expected.AbsoluteUri, null);
                redirected.Headers.Accept.ParseAdd("text/event-stream");
                return await NativeHttp.SendAsync(client, redirected, ct);
            }
        }
        if (response.IsSuccessStatusCode) return response;
        using (response) { response.EnsureSuccessStatusCode(); }
        throw new IOException("Dust did not return an event stream.");
    }

    private static HttpRequestMessage Message(string key, HttpMethod method, string path, object? body)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", key);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        return request;
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, string key, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = Message(key, method, "api/v1/" + path, body);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
    }

    private static bool IsSegment(string id) => id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static string Segment(string id) => IsSegment(id) ? id : throw new ProviderRequestException("Invalid Dust resource ID.");
    private static string Cursor(string cursor) => cursor.Length <= 512 && !cursor.Any(char.IsControl) ? cursor : throw new ProviderRequestException("Invalid Dust event cursor.");
    private static string Required(JsonElement raw, string name) => String(raw, name) is { Length: > 0 } value ? value : throw new JsonException($"Missing Dust {name}.");
}
