using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed class AudomeAgent(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection)
    : SessionAgentWire(AudomeProvider.Id, "Audome Creative Agent", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    private const string Id = AudomeProvider.Id;
    internal const string SessionTool = "audome_conversation";
    internal const string ReceiptPrefix = "audome-conversation-";
    internal const string ApprovalPrefix = "audome-approval-";
    protected override bool RevealSessionId => false;

    public override async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, false, headers, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseIncompleteEvent incomplete) return incomplete.Response;
            if (part is ResponseFailed failed) return failed.Response;
        }
        throw new JsonException("Audome did not return a terminal agent result.");
    }

    public override IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => RunAsync(request, true, headers, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, bool stream,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (previous, text, decisions) = ReadInput(request);
        var key = Key();
        var body = new JsonObject { ["model"] = "auto", ["stream"] = stream };
        if (previous is not null) body["conversation_id"] = previous.Session;
        if (decisions.Length > 0)
        {
            if (decisions is not [var decision] || text is not null || previous is not { Active: true, Approvals.Count: 1 }
                || decision.Approve is not { } approve || decision.ApprovalRequestId is not { } approvalRequestId
                || !previous.Approvals.TryGetValue(approvalRequestId, out var action))
                throw new ProviderRequestException("Invalid or unavailable Audome approval for this conversation.", 403);
            body["confirm"] = new JsonObject { ["actionId"] = action, ["approve"] = approve };
        }
        else
        {
            if (previous?.Active == true) throw new ProviderRequestException("Respond to the pending Audome approval before sending another message.", 409);
            if (text is null) throw new ProviderRequestException("Audome requires a new message or an explicit approval decision.", 422);
            body["message"] = text;
            var options = Options(request);
            foreach (var name in new[] { "attachments", "mentions", "confirm_above" })
                if (options.TryGetValue(name, out var value)) body[name] = Copy(value);
        }

        using var client = Client();
        // An approval is a single explicit write. Do not retry it or inherit a caller's idempotency key.
        var forwarded = decisions.Length == 0 ? headers : headers.Where(p => !p.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        using var outgoing = NativeHttp.Post("agent/chat", body, NativeHttp.Bearer(key), forwarded, Json, stream ? "text/event-stream" : "application/json");
        using var response = await NativeHttp.SendAsync(client, outgoing, ct);
        var wire = new AgentResponses(AgentModel, Id);
        if (stream) yield return wire.Created();
        var nativeEvents = new List<object>();
        var textBuffer = new StringBuilder();
        var visible = "";
        int? textIndex = null;
        var conversation = previous?.Session;
        JsonElement pending = default, final = default, cost = default;
        var rawResults = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (stream)
        {
            await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(response, ct))
            {
                if (data == "[DONE]") break;
                using var document = JsonDocument.Parse(data);
                var frame = document.RootElement;
                switch (eventName)
                {
                    case "conversation":
                        ReadConversation(String(frame, "id"));
                        break;
                    case "delta":
                        if (String(frame, "text") is not { Length: > 0 } delta) break;
                        if (textIndex is null)
                        {
                            textIndex = wire.NextIndex;
                            foreach (var part in wire.StartText()) yield return part;
                        }
                        textBuffer.Append(delta);
                        var next = AgentWireMetadata.VisibleText(textBuffer.ToString(), key);
                        if (next.Length > visible.Length) yield return wire.TextDelta(textIndex.Value, next[visible.Length..]);
                        visible = next;
                        continue;
                    case "step":
                        Collect(Property(Property(frame, "step"), "results"));
                        break;
                    case "confirm":
                        pending = Property(frame, "action").Clone();
                        break;
                    case "cost":
                        cost = frame.Clone();
                        break;
                    case "error":
                        throw new IOException("Audome reported an agent stream error.");
                    case "done":
                        ReadConversation(String(frame, "conversationId"));
                        final = frame.Clone();
                        break;
                }
                nativeEvents.Add(new { type = eventName, data = EventDetails(frame, eventName) });
                if (final.ValueKind != JsonValueKind.Undefined) break;
            }
            if (final.ValueKind == JsonValueKind.Undefined) throw new IOException("Audome agent stream ended without a terminal event.");
        }
        else
        {
            final = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            ReadConversation(String(final, "conversation_id"));
            textBuffer.Append(String(final, "reply"));
            foreach (var step in Array(Property(final, "steps"))) Collect(Property(step, "results"));
            Collect(Property(final, "results"));
            pending = Property(final, "confirm");
        }
        if (conversation is null) throw new JsonException("Audome did not return a conversation reference.");

        var fullText = AgentWireMetadata.VisibleText(textBuffer.ToString(), key, final: true);
        if (textIndex is { } index)
        {
            if (fullText.Length > visible.Length) yield return wire.TextDelta(index, fullText[visible.Length..]);
            foreach (var part in wire.EndText(index, fullText)) yield return part;
        }
        else if (fullText.Length > 0) wire.Add(wire.Message(fullText));

        foreach (var item in rawResults.Values)
        {
            var kind = String(item, "kind");
            var url = String(item, "url");
            var mime = String(item, "mime_type") ?? (kind switch { "image" => "image/png", "video" => "video/mp4",
                "audio" or "music" or "sfx" or "voice" or "speech" => "audio/mpeg", _ => null });
            var content = new List<object>();
            if (url is { Length: > 0 } && mime is not null && !url.Contains(key, StringComparison.Ordinal))
                content.Add(new { type = "resource_link", uri = PublicMediaDelivery.RequirePublicHttpsUri(url).AbsoluteUri,
                    name = String(item, "id") ?? kind, mimeType = mime });
            var result = AgentWireMetadata.Activity(Id, $"mcp_audome_{Guid.NewGuid():N}", "audome_creation",
                Element(new { content, structuredContent = Safe(item, key) }));
            foreach (var part in wire.Tool(result)) yield return part;
        }

        ResponseMcpApprovalRequestItem? approval = null;
        Dictionary<string, string>? actions = null;
        if (pending.ValueKind == JsonValueKind.Object)
        {
            if (String(pending, "actionId") is not { } nativeAction || !Identifier(nativeAction))
                throw new JsonException("Audome returned an invalid approval action.");
            var approvalId = ApprovalPrefix + Guid.NewGuid().ToString("N");
            var arguments = ToObject(Safe(pending, key));
            arguments.Remove("actionId");
            approval = new() { Id = approvalId, ServerLabel = Id, Name = String(pending, "tool") ?? "audome_action", Arguments = arguments.ToJsonString(Json) };
            actions = new(StringComparer.Ordinal) { [approvalId] = nativeAction };
        }
        else if (String(final, "stop") is "confirm" or "requires_action")
            throw new JsonException("Audome stopped for approval without supplying an action.");

        var (receipt, _) = Receipt(conversation, null, approval is not null, actions);
        foreach (var part in wire.Tool(receipt)) yield return part;
        if (approval is not null)
            foreach (var part in wire.Approval(approval)) yield return part;

        var usage = AudomeProvider.Usage(final, response);
        var usageDetails = ToObject(usage);
        if ((Amount(cost, "turnCredits") ?? Amount(final, "credits")) is { } credits)
        {
            usageDetails["credits"] ??= credits;
            usageDetails["cost"] ??= credits / 100m;
        }
        var charges = Element(usageDetails);
        var resultMetadata = new { events = nativeEvents, result = EventDetails(final, null), usage = charges, costs = Safe(cost, key) };
        var state = wire.Result(approval is null ? "completed" : "incomplete", resultMetadata);
        if (Amount(charges, "cost") is { } usd)
            state.Metadata = new() { ["gateway"] = Element(new { cost = usd, currency = "USD" }) };
        if (approval is not null) state.IncompleteDetails = Element(new { reason = "requires_action" });
        yield return approval is null ? wire.Finished(state) : wire.Incomplete(state);

        void ReadConversation(string? value)
        {
            if (value is null) return;
            if (!Identifier(value) || conversation is not null && conversation != value)
                throw new JsonException("Audome returned a different agent conversation.");
            conversation = value;
        }

        void Collect(JsonElement list)
        {
            foreach (var item in Array(list))
                if ((String(item, "id") ?? String(item, "url")) is { } id) rawResults[id] = item.Clone();
        }

        JsonElement EventDetails(JsonElement frame, string? eventName)
        {
            var safe = ToObject(Safe(frame, key));
            if (eventName == "conversation") safe.Remove("id");
            safe.Remove("conversation_id");
            safe.Remove("conversationId");
            foreach (var name in new[] { "confirm", "action" })
                if (safe[name] is JsonObject action) action.Remove("actionId");
            return Element(safe);
        }
    }

    private static decimal? Amount(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetDecimal(out var result) && result >= 0 ? result : null;
}
