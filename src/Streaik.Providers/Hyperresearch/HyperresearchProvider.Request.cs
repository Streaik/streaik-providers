using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Hyperresearch;

internal sealed partial class HyperresearchProvider
{
    private const string ClarifyPrefix = "call_hyperresearch_clarify_";
    private sealed record Reply(string RunId, int Round, string Action, JsonElement Content);
    private sealed record Plan(string Tier, string? RunId, string? Cursor, string? IdempotencyKey,
        Dictionary<string, JsonElement> Options, Reply? Reply);
    private sealed record Question(string Axis, string Text, string? Assumption);

    private static Plan Prepare(ResponseRequest request, IReadOnlyDictionary<string, string> headers)
    {
        if (request.Model is not ("light" or "premier") || request.PreviousResponseId is not null || request.Conversation is not null)
            throw new ProviderRequestException("Use hyperresearch/light or hyperresearch/premier with a query or a run reference, not a conversation.", 422);
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } value ? value.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("Hyperresearch does not execute client tools.", 422);

        var options = AgentWireMetadata.ScopedOptions(request, Id, Reserved);
        var reply = ReadReply(request);
        var explicitRun = TakeString("run_id");
        var cursorOption = TakeString("last_event_id");
        var explicitCursor = Header("Last-Event-ID") ?? cursorOption;
        var idempotency = TakeString("idempotency_key");
        var idempotencyHeader = Header("Idempotency-Key");
        if (idempotency is not null && idempotencyHeader is not null && idempotency != idempotencyHeader)
            throw new ProviderRequestException("Conflicting Hyperresearch idempotency keys.");
        idempotency ??= idempotencyHeader;
        if (idempotency is not null && (idempotency.Length is < 1 or > 255 || !idempotency.All(c => c is >= ' ' and <= '~')))
            throw new ProviderRequestException("Invalid Hyperresearch idempotency key.");

        var receipt = AgentWireMetadata.Receipt(request, Id, RunTool, ReceiptPrefix, "run_id");
        if (reply is not null && explicitRun is not null && explicitRun != reply.RunId)
            throw new ProviderRequestException("Hyperresearch run_id does not match the clarification reply.");
        var newQuery = options.ContainsKey("query") || request.Input?.Text is { Length: > 0 }
            || request.Input?.Items?.LastOrDefault() is ResponseInputMessage { Role: ResponseRole.User };
        var receiptRun = String(receipt, "run_id");
        var runId = reply?.RunId ?? explicitRun ?? (newQuery ? null : receiptRun);
        var cursor = explicitCursor ?? (runId is not null && runId == receiptRun ? String(receipt, "last_event_id") : null);
        if (cursor is "" or "-1") cursor = null;
        if (cursor is not null && !ValidCursor(cursor)) throw new ProviderRequestException("Invalid Hyperresearch event cursor.");
        if (runId is not null)
        {
            if (!ValidId(runId)) throw new ProviderRequestException("Invalid Hyperresearch run ID.");
            if (options.ContainsKey("query")) throw new ProviderRequestException("Do not supply a native query when reattaching to a Hyperresearch run.");
            return new(request.Model, runId, cursor, null, options, reply);
        }

        if (cursor is not null) throw new ProviderRequestException("A Hyperresearch event cursor requires a run ID.");
        var query = options.TryGetValue("query", out var nativeQuery) ? ReadString(nativeQuery, "query") : AgentResponses.LatestText(request);
        if (string.IsNullOrWhiteSpace(query) || query.Length > 20_000)
            throw new ProviderRequestException("Hyperresearch requires a text query of 1 to 20000 characters.");
        if (options.TryGetValue("tier", out var tier) && ReadString(tier, "tier") != request.Model)
            throw new ProviderRequestException("The Hyperresearch tier must match the selected model.");
        options["query"] = Element(query);
        options["tier"] = Element(request.Model);
        return new(request.Model, null, null, idempotency, options, null);

        string? Header(string name) => headers.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        string? TakeString(string field) => options.Remove(field, out var item) ? ReadString(item, field) : null;
    }

    private static Reply? ReadReply(ResponseRequest request)
    {
        if (request.Input?.Items?.LastOrDefault() is not ResponseFunctionCallOutputItem { CallId: { } callId } output
            || !callId.StartsWith(ClarifyPrefix, StringComparison.Ordinal)) return null;
        var rest = callId.AsSpan(ClarifyPrefix.Length);
        if (rest.Length < 5 || rest[0] is not ('1' or '2') || rest[1] != '_' || !ValidId(rest[2..].ToString()))
            throw new ProviderRequestException("Invalid Hyperresearch clarification call ID.");
        JsonElement response;
        try { response = output.Output is { Length: > 0 } json ? JsonSerializer.Deserialize<JsonElement>(json) : default; }
        catch (JsonException) { throw new ProviderRequestException("Invalid Hyperresearch clarification form response."); }
        var action = String(response, "action");
        var content = Property(response, "content");
        if (action is not ("accept" or "decline" or "cancel") || action == "accept" && content.ValueKind != JsonValueKind.Object)
            throw new ProviderRequestException("Invalid Hyperresearch clarification form response.");
        return new(rest[2..].ToString(), rest[0] - '0', action, content);
    }

    private static Dictionary<string, JsonElement> ClarifyBody(JsonElement snapshot, Reply reply, Dictionary<string, JsonElement> options)
    {
        var questions = Questions(snapshot);
        if (questions.Length == 0) throw new ProviderRequestException("This Hyperresearch run has no usable clarification questions.");
        foreach (var field in reply.Content.EnumerateObject())
            if (!questions.Any(q => q.Axis == field.Name) || field.Value.ValueKind != JsonValueKind.String || field.Value.GetString()!.Length > 600)
                throw new ProviderRequestException("Invalid Hyperresearch clarification answer. Use a current question axis and up to 600 characters.");
        // An empty answer is the documented opt-in to the stated assumption for that question.
        var body = new Dictionary<string, JsonElement> { ["answers"] = Element(questions.Select(q => new
            { axis = q.Axis, answer = String(reply.Content, q.Axis) ?? "" })) };
        if (options.TryGetValue("expect_free", out var expectFree))
        {
            if (expectFree.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ProviderRequestException("Hyperresearch expect_free must be a boolean.");
            body["expect_free"] = expectFree;
        }
        return body;
    }

    private static ResponseFunctionCallItem? ClarificationForm(Run run)
    {
        if (ClarificationRound(run.Snapshot) is not { } round) return null;
        var questions = Questions(run.Snapshot);
        if (questions.Length == 0) return null;
        return new()
        {
            Id = $"fc_hyperresearch_{Guid.NewGuid():N}", CallId = $"{ClarifyPrefix}{round}_{run.Id}",
            Name = EchoProvider.InputRequiredTool, Status = "completed",
            Arguments = Element(new
            {
                mode = "form", message = "Clarify the research question.",
                requestedSchema = new
                {
                    type = "object",
                    properties = questions.ToDictionary(q => q.Axis, q => new
                    {
                        type = "string", title = q.Text, description = q.Assumption is { Length: > 0 } assumption
                            ? $"If left blank: {assumption}" : null,
                        maxLength = 600
                    }, StringComparer.Ordinal)
                }
            }).GetRawText()
        };
    }

    private static int? ClarificationRound(JsonElement snapshot)
    {
        var round = Property(Property(snapshot, "clarification"), "round");
        return round.ValueKind == JsonValueKind.Number && round.TryGetInt32(out var n) && n is 1 or 2 ? n : null;
    }

    private static Question[] Questions(JsonElement snapshot)
    {
        var questions = Array(Property(Property(snapshot, "clarification"), "questions")).Take(4).ToArray();
        if (questions.Length is 0 or > 3) return [];
        var used = new HashSet<string>(StringComparer.Ordinal);
        var fields = new List<Question>(questions.Length);
        foreach (var question in questions)
        {
            var axis = String(question, "axis");
            var text = String(question, "question");
            if (axis is not { Length: > 0 and <= 64 } || axis.Any(char.IsControl) || !used.Add(axis) || string.IsNullOrWhiteSpace(text))
                return [];
            fields.Add(new(axis, text, String(question, "assumption")));
        }
        return [.. fields];
    }

    private static string ReadString(JsonElement value, string field) => value.ValueKind == JsonValueKind.String ? value.GetString()!
        : throw new ProviderRequestException($"Hyperresearch {field} must be a string.");
}
