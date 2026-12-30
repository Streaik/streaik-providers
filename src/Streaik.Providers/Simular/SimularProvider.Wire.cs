using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SimularProvider
{
    private static ProviderRequestException Mismatch() => new("Unrelated Simular session or turn.", 403);

    private static Dictionary<string, object> Decision(SessionAgentReference previous, JsonElement result,
        ResponseMcpApprovalResponseItem[] replies, Dictionary<string, JsonElement> fields)
    {
        if (String(result, "status") != "needs_input" || replies is not [var reply] || reply.Approve is not bool approve
            || reply.ApprovalRequestId is not { } id || previous.Approvals?.GetValueOrDefault(id) is not { } approvalId)
            throw new ProviderRequestException("Invalid or expired Simular approval.", 403);
        var answer = new Dictionary<string, object> { ["approvalId"] = approvalId, ["response"] = approve ? "yes" : "no" };
        if (approve && previous.State is { } state && String(state, "approvalType") == "choice")
        {
            var selections = fields.GetValueOrDefault("selections");
            if (!Array(selections).Any() || Array(selections).Any(group => !Array(group).Any() || Array(group).Any(v => v.ValueKind != JsonValueKind.String)))
                throw new ProviderRequestException("Simular choice approvals require grouped selections.", 422);
            answer["selections"] = selections;
        }
        else if (fields.ContainsKey("selections")) throw new ProviderRequestException("Unexpected approval selections.", 422);
        return answer;
    }

    private static void Verify(JsonElement record, string machine, string session, string turn)
    {
        if (String(record, "turnId") != turn || String(record, "machineId") is { } m && m != machine
            || String(record, "sessionId") is { } s && s != session) throw Mismatch();
    }

    private static Dictionary<string, JsonElement> Message(Dictionary<string, JsonElement> fields, ResponseRequest request,
        string text, string machine)
    {
        fields.Remove("session_action");
        fields["machineId"] = Element(machine);
        fields["message"] = Element(text);
        fields["wait"] = Element(true);
        fields.TryAdd("model", Element("auto"));
        fields.TryAdd("autonomous", Element(false));
        if (fields["model"].ValueKind != JsonValueKind.String || fields["autonomous"].ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ProviderRequestException("Invalid Sai model or autonomous option.", 422);
        if (fields.TryGetValue("attachments", out var files) && (files.ValueKind != JsonValueKind.Array
            || Array(files).Any(file => String(file, "fileId") is not { Length: > 0 })))
            throw new ProviderRequestException("Simular attachments require a native upload reference.", 422);
        var options = new Dictionary<string, JsonElement>();
        if (fields.TryGetValue("options", out var native))
        {
            if (native.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Invalid Simular options.", 422);
            foreach (var field in native.EnumerateObject())
                if (field.Name is "output_schema" or "inputs" or "success_criteria" or "idempotency_key" or "recordTrajectory" or "thinkingLevel")
                    options[field.Name] = field.Value;
                else throw new ProviderRequestException("Unsupported Simular structured option.", 422);
        }
        var format = Property(Element(request.Text), "format");
        if (String(format, "type") == "json_schema" && Property(format, "schema") is { ValueKind: JsonValueKind.Object } schema)
            options.TryAdd("output_schema", schema);
        if (options.Count != 0) fields["options"] = Element(options);
        return fields;
    }

    // Text in a live frame may precede checks or even a failed turn. Only turn.output is authoritative.
    private static IEnumerable<ResponseStreamPart> Event(AgentResponses wire, JsonElement frame, string key)
    {
        var safe = Safe(frame, key);
        yield return wire.InProgress(new { @event = safe }, includeOutput: false);
        var type = String(safe, "type");
        var progress = type switch
        {
            "reasoning-delta" => String(safe, "delta"),
            "data-status" or "data-progress" => String(Property(safe, "data"), "text"),
            _ => null
        };
        if (progress is { Length: > 0 })
        {
            var index = wire.NextIndex;
            var id = $"simular-progress-{Guid.NewGuid():N}";
            yield return wire.StartReasoning(id);
            yield return wire.ReasoningDelta(index, progress, id);
            foreach (var part in wire.EndReasoning(index, progress, id)) yield return part;
        }
        if (type is "tool-input-available" or "tool-output-error")
        {
            var item = AgentWireMetadata.Activity(Id, $"simular-step-{Guid.NewGuid():N}", String(safe, "toolName") ?? "simular_step",
                safe, failed: type == "tool-output-error");
            foreach (var part in wire.Tool(item)) yield return part;
        }
    }

    private static ResponseUsage? Usage(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return null;
        int? Count(string name) => Number(raw, name) is long n ? (int)Math.Min(int.MaxValue, n) : null;
        var read = Count("cacheReadTokens");
        var write = Count("cacheWriteTokens");
        var input = SumTokens(Count("inputTokens"), read, write);
        var output = Count("outputTokens");
        return new() { InputTokens = input, OutputTokens = output, TotalTokens = SumTokens(input, output), Raw = raw,
            InputTokensDetails = read is null && write is null ? null : new() { CachedTokens = read, CacheWriteTokens = write } };
    }
}
