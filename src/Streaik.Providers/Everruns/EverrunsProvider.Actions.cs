using System.Security.Cryptography;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class EverrunsProvider
{
    private sealed record Approval(string Id, string Call, string Tool, JsonElement Arguments, string? Risk);
    private sealed record Question(string Id, string Field, string Kind, string Header, string Prompt, string[] Labels, bool Multi, bool Other)
    {
        internal string OtherField => Field + "_other";
    }
    private sealed record QuestionSet(string Id, string Call, Question[] Questions, bool Secret);

    private static bool Paused(JsonElement snapshot) => String(snapshot, "status") is "waitingforinput" or "waitingfortoolresults"
        || Array(Property(snapshot, "pending_approvals")).Any() || Array(Property(snapshot, "pending_questions")).Any();

    private static IEnumerable<ResponseStreamPart> Pause(AgentResponses wire, Run run, JsonElement snapshot, string key, ResponseMcpCallItem receipt)
    {
        var approvals = Approvals(run, snapshot);
        var questions = Questions(run, snapshot);
        foreach (var part in wire.Tool(receipt)) yield return part;
        string reason;
        if (approvals.Count > 0)
        {
            reason = "tool_approval";
            foreach (var approval in approvals)
            {
                var arguments = SafeArguments(approval, key);
                foreach (var part in wire.Approval(new()
                {
                    Id = approval.Id, Name = Redact(approval.Tool, key), Arguments = arguments.GetRawText(), ServerLabel = Id,
                    AdditionalProperties = approval.Risk is { } risk ? new() { ["risk"] = Element(Redact(risk, key)) } : null
                })) yield return part;
            }
        }
        else if (questions is { Secret: false, Questions.Length: > 0 })
        {
            reason = "user_input";
            foreach (var part in wire.Function(Form(questions, key))) yield return part;
        }
        else
        {
            reason = "requires_action";
            var notice = questions?.Secret == true
                ? "Everruns needs a credential. Complete the request in Everruns; do not send the credential in this chat."
                : "Everruns is waiting for input that this channel cannot submit. Continue in Everruns.";
            foreach (var part in wire.Text(notice)) yield return part;
        }
        var result = wire.Result("incomplete", run.Metadata(reason));
        result.IncompleteDetails = Element(new { reason = "requires_action" });
        yield return wire.Incomplete(result);
    }

    private static async Task SubmitAsync(HttpClient client, string key, string path, Run run, JsonElement snapshot,
        ResponseInputItem[] history, ResponseMcpApprovalResponseItem[] approvalReplies, ResponseFunctionCallOutputItem[] questionReplies, CancellationToken ct)
    {
        var approvals = Approvals(run, snapshot);
        if (approvalReplies.Length > 0)
        {
            // Everruns resolves omitted calls as denied. Never submit an incomplete client batch.
            if (approvals.Count == 0 || approvalReplies.Length != approvals.Count) throw StaleAction();
            var decisions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var reply in approvalReplies)
            {
                var approval = approvals.SingleOrDefault(pending => pending.Id == reply.ApprovalRequestId);
                if (approval is null || reply.Approve is not { } allowed || !decisions.TryAdd(approval.Call, allowed ? "allow" : "reject")) throw StaleAction();
                var originals = history.OfType<ResponseMcpApprovalRequestItem>().Where(item => item.Id == approval.Id);
                if (originals.Any(item => item.ServerLabel != Id || item.Name != Redact(approval.Tool, key)
                    || item.Arguments is not { } arguments || !JsonElement.DeepEquals(Parse(arguments), SafeArguments(approval, key)))) throw StaleAction();
            }
            var submitted = await PostAsync(client, key, path + "/tool-approvals",
                new { decisions = decisions.Select(pair => new { tool_call_id = pair.Key, decision = pair.Value }) }, ct);
            var resolved = Array(Property(submitted, "resolved")).ToArray();
            if (resolved.Length != decisions.Count || decisions.Any(pair => resolved.Count(item => String(item, "tool_call_id") == pair.Key
                && String(item, "outcome") == pair.Value) != 1)) throw StaleAction();
            return;
        }

        var questions = Questions(run, snapshot);
        if (approvals.Count != 0 || questions is not { Secret: false, Questions.Length: > 0 } set || questionReplies is not [var answer]
            || set.Id != answer.CallId || answer.Output is not { } replyJson) throw StaleAction();
        var response = Parse(replyJson);
        var action = String(response, "action");
        var status = action switch { "accept" => "answered", "decline" or "cancel" => "declined", _ => throw StaleAction() };
        var answers = status == "answered" ? Answers(set, Property(response, "content"), key) : [];
        var recorded = await PostAsync(client, key, path + "/question-answers", new { tool_call_id = set.Call, status, answers }, ct);
        if (String(recorded, "status") != status) throw StaleAction();
    }

    private static IReadOnlyList<Approval> Approvals(Run run, JsonElement snapshot)
    {
        var rows = Array(Property(snapshot, "pending_approvals")).ToArray();
        var group = rows.Where(p => !Expired(p) && Property(p, "answerable").ValueKind != JsonValueKind.False)
            .GroupBy(p => String(p, "session_id") ?? run.Session, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).FirstOrDefault();
        if (group is null) return [];
        var calls = group.OrderBy(row => String(row, "tool_call_id"), StringComparer.Ordinal).ToArray();
        var ids = calls.Select(row => String(row, "tool_call_id")).ToArray();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length || ids.Any(id => !Identifier(id))
            || calls.Any(row => String(row, "tool_name") is not { Length: > 0 and <= 256 })) return [];
        var batch = Element(calls.Select(row => new { call = String(row, "tool_call_id"), expiry = String(row, "expires_at") }));
        return calls.Select((row, i) => new Approval(ActionId(ApprovalPrefix, run, group.Key, ids[i]!, batch), ids[i]!, String(row, "tool_name")!,
            Property(row, "arguments"), String(row, "risk"))).ToArray();
    }

    private static QuestionSet? Questions(Run run, JsonElement snapshot)
    {
        var row = Array(Property(snapshot, "pending_questions")).Where(p => !Expired(p))
            .OrderBy(p => String(p, "tool_call_id"), StringComparer.Ordinal).FirstOrDefault();
        if (String(row, "tool_call_id") is not { } call || !Identifier(call)) return null;
        var data = Property(row, "questions");
        var id = ActionId(QuestionPrefix, run, String(row, "session_id") ?? run.Session, call,
            Element(new { questions = data, expires_at = String(row, "expires_at") }));
        var rows = Array(data).ToArray();
        if (rows.Any(p => String(p, "kind") == "secret")) return new(id, call, [], true);
        var questions = new List<Question>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var question in rows)
        {
            var kind = String(question, "kind") ?? "choice";
            var questionId = String(question, "id");
            if (questionId is not { Length: > 0 and <= 256 } || !ids.Add(questionId) || kind is not ("choice" or "text")
                || String(question, "question") is not { Length: > 0 } prompt) return null;
            var labels = Array(Property(question, "options")).Select(option => String(option, "label")).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            if (kind == "choice" && labels.Length == 0) return null;
            questions.Add(new(questionId, $"question_{questions.Count + 1}", kind, String(question, "header") ?? prompt, prompt, labels,
                Flag(question, "multi_select"), Flag(question, "allow_other")));
        }
        return new(id, call, [.. questions], false);
    }

    private static ResponseFunctionCallItem Form(QuestionSet set, string key)
    {
        var fields = new Dictionary<string, object>(StringComparer.Ordinal);
        var required = new List<string>();
        foreach (var q in set.Questions)
        {
            var title = Redact(q.Header, key);
            var description = Redact(q.Prompt, key);
            var choices = q.Labels.Select(label => Redact(label, key)).ToArray();
            fields[q.Field] = q.Kind == "text" ? new { type = "string", title, description }
                : q.Multi ? new { type = "array", title, description, items = new { type = "string", @enum = choices } }
                : new { type = "string", title, description, @enum = choices };
            if (q.Kind == "choice" && q.Other) fields[q.OtherField] = new { type = "string", title = $"{title}: Other" };
            else required.Add(q.Field);
        }
        return new() { Id = "fc_" + set.Id, CallId = set.Id, Name = EchoProvider.InputRequiredTool, Status = "completed",
            Arguments = Element(new { mode = "form", message = "Everruns is waiting for your answer.",
                requestedSchema = new { type = "object", properties = fields, required } }).GetRawText() };
    }

    private static object[] Answers(QuestionSet set, JsonElement values, string key)
    {
        if (values.ValueKind != JsonValueKind.Object || values.EnumerateObject().Any(field => !set.Questions.Any(q => q.Field == field.Name
            || q.Kind == "choice" && q.Other && q.OtherField == field.Name))) throw StaleAction();
        return set.Questions.Select(q =>
        {
            var value = Property(values, q.Field);
            if (q.Kind == "text")
            {
                var text = String(values, q.Field);
                if (string.IsNullOrWhiteSpace(text)) throw StaleAction();
                return (object)new { id = q.Id, other_text = text };
            }
            var selected = value.ValueKind switch
            {
                JsonValueKind.Undefined or JsonValueKind.Null => [],
                JsonValueKind.String when !q.Multi => new[] { value.GetString()! },
                JsonValueKind.Array when q.Multi && value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String) => value.EnumerateArray().Select(item => item.GetString()!).ToArray(),
                _ => throw StaleAction()
            };
            var otherValue = Property(values, q.OtherField);
            if (otherValue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String)) throw StaleAction();
            var other = otherValue.ValueKind == JsonValueKind.String ? otherValue.GetString() : null;
            if (string.IsNullOrWhiteSpace(other)) other = null;
            if (selected.Distinct(StringComparer.Ordinal).Count() != selected.Length || selected.Length == 0 && other is null
                || other is not null && (!q.Other || !q.Multi && selected.Length != 0)) throw StaleAction();
            var native = selected.Select(label =>
            {
                var matches = q.Labels.Where(option => Redact(option, key) == label).ToArray();
                return matches.Length == 1 ? matches[0] : throw StaleAction();
            }).ToArray();
            return new { id = q.Id, selected = native, other_text = other };
        }).ToArray();
    }

    private static bool Expired(JsonElement row) => String(row, "expires_at") is { } timestamp
        && (!DateTimeOffset.TryParse(timestamp, System.Globalization.CultureInfo.InvariantCulture, out var expires) || expires <= DateTimeOffset.UtcNow);

    private static string ActionId(string prefix, Run run, string route, string call, JsonElement batch)
        => prefix + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { run.Session, run.Turn, route, call, batch }, Json)));

    private static JsonElement SafeArguments(Approval approval, string key) => approval.Arguments.ValueKind == JsonValueKind.Object
        ? NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(approval.Arguments), key) : Element(new { });

    private static JsonElement Parse(string input)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(input); }
        catch (JsonException) { throw StaleAction(); }
    }
}
