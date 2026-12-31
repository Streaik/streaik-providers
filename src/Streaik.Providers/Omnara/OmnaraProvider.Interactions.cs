using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class OmnaraProvider
{
    private static ProviderRequestException Stale() => new("Missing, stale or mismatched Omnara interaction.", 409);
    private static string ActionId(JsonElement row) => "omnara-action-" + String(row, "id");

    private async Task<JsonElement> Open(string path, CancellationToken ct, string? expected = null)
    {
        await foreach (var row in Pages(path + "/interactions?state=open&include_subagents=true", ct))
        {
            if (String(row, "state") != "open" || expected is not null && String(row, "id") != expected) continue;
            if (!Valid(String(row, "agent_id"), "agt_") || !Valid(String(row, "id"), "int_")
                || String(row, "interaction_kind") is not ("permission" or "question")) throw Stale();
            return row;
        }
        return default;
    }

    private static ResponseFunctionCallItem Form(JsonElement row)
    {
        var form = Property(row, "request");
        var properties = new Dictionary<string, object>();
        var required = new List<string>();
        foreach (var q in Array(Property(form, "questions")))
        {
            var field = $"q{required.Count}";
            required.Add(field);
            var options = Array(Property(q, "options")).ToArray();
            var choices = options.Select((item, index) => new { @const = index.ToString(), title = String(item, "label") });
            var title = String(q, "prompt");
            properties[field] = Property(q, "multiple").ValueKind == JsonValueKind.True
                ? new { type = "array", title, minItems = 1, items = new { type = "string", anyOf = choices } }
                : new { type = "string", title, oneOf = choices };
            if (options.Any(item => Property(item, "allows_text").ValueKind == JsonValueKind.True))
                properties[field + "_text"] = new { type = "string", title = title + " (text)" };
        }
        return new() { Id = "fc_" + String(row, "id"), Name = "ai_input_required", CallId = ActionId(row), Status = "completed",
            Arguments = Element(new { mode = "form", message = String(form, "title"), requestedSchema = new { type = "object", properties, required } }).GetRawText() };
    }

    private static Dictionary<string, JsonElement>? Resolve(JsonElement row, ResponseMcpApprovalResponseItem[] replies, ResponseFunctionCallOutputItem? result)
    {
        var id = ActionId(row);
        if (String(row, "interaction_kind") == "permission")
        {
            if (result is not null || replies.Length != 1 || replies[0].ApprovalRequestId != id || replies[0].Approve is not { } allowed) throw Stale();
            return new() { ["answers"] = Element(new[] { new { option_indices = new[] { allowed ? 0 : 1 } } }) };
        }
        if (replies.Length != 0 || result?.CallId != id || result.Output is not { } output) throw Stale();
        var submitted = JsonSerializer.Deserialize<JsonElement>(output);
        if (String(submitted, "action") is "decline" or "cancel") return null;
        if (String(submitted, "action") != "accept") throw Stale();
        var content = Property(submitted, "content");
        var answers = new List<Dictionary<string, JsonElement>>();
        foreach (var q in Array(Property(Property(row, "request"), "questions")))
        {
            var field = $"q{answers.Count}";
            var options = Array(Property(q, "options")).ToArray();
            var selected = Property(content, field);
            var values = selected.ValueKind == JsonValueKind.Array ? Array(selected).ToArray() : [selected];
            if (values.Length == 0 || values.Length > 1 && Property(q, "multiple").ValueKind != JsonValueKind.True) throw Stale();
            var indices = new List<int>();
            foreach (var value in values)
            {
                if (value.ValueKind != JsonValueKind.String || !int.TryParse(value.GetString(), out var i) || i < 0 || i >= options.Length || indices.Contains(i)) throw Stale();
                indices.Add(i);
            }
            var answer = new Dictionary<string, JsonElement> { ["option_indices"] = Element(indices) };
            if (String(content, field + "_text") is { Length: > 0 } text)
            {
                if (!indices.Any(i => Property(options[i], "allows_text").ValueKind == JsonValueKind.True)) throw Stale();
                answer["text"] = Element(text);
            }
            answers.Add(answer);
        }
        return new() { ["answers"] = Element(answers) };
    }
}
