using System.Globalization;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.SproutsData;

internal sealed partial class SproutsDataProvider
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "stream" };
    private sealed record Plan(string Operation, string? RunId, string? EventId, string? Cursor, int? Limit,
        Dictionary<string, JsonElement> Body);

    private static Plan Prepare(ResponseRequest request, IReadOnlyDictionary<string, string> headers, bool stream)
    {
        if (request.Model != ModelId || request.PreviousResponseId is not null || request.Conversation is not null)
            throw new ProviderRequestException("Use sproutsdata/agent-run with a query or a run reference, not a conversation.", 422);
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } toolChoice ? toolChoice.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("SproutsData does not execute client tools.", 422);

        var body = AgentWireMetadata.ScopedOptions(request, Id, Reserved);
        var operation = TakeString("operation") ?? "run";
        if (operation is not ("run" or "start" or "get" or "list" or "results" or "cancel"))
            throw new ProviderRequestException("Unsupported SproutsData run operation.", 422);

        var explicitRun = TakeString("run_id");
        var eventId = TakeString("last_event_id");
        var header = headers.FirstOrDefault(pair => pair.Key.Equals("Last-Event-ID", StringComparison.OrdinalIgnoreCase)).Value;
        eventId = header ?? eventId;
        var hasCursor = body.ContainsKey("cursor");
        var cursor = TakeString("cursor");
        int? limit = null;
        if (body.Remove("limit", out var limitValue))
        {
            if (limitValue.ValueKind != JsonValueKind.Number || !limitValue.TryGetInt32(out var count) || count is < 1 or > 100)
                throw new ProviderRequestException("SproutsData limit must be an integer from 1 to 100.", 422);
            limit = count;
        }

        var hasNewQuery = body.ContainsKey("query") || request.Input?.Text is not null
            || request.Input?.Items?.LastOrDefault() is ResponseInputMessage { Role: ResponseRole.User };
        var receipt = AgentWireMetadata.Receipt(request, Id, RunTool, ReceiptPrefix, "run_id");
        var receiptRun = String(receipt, "run_id");
        var runId = explicitRun ?? (operation is "start" or "list" || operation == "run" && hasNewQuery ? null : receiptRun);
        var starting = runId is null && operation is "run" or "start";
        if ((operation is "list" or "start" && runId is not null) ||
            (operation is "get" or "results" or "cancel" && runId is null))
            throw new ProviderRequestException("SproutsData get, results and cancel require a run ID; list and start do not take one.", 422);
        if (runId is not null && !ValidRunId(runId)) throw new ProviderRequestException("Invalid SproutsData run ID.", 422);
        if (eventId is not null && (!stream || operation != "run" || runId is null || !ValidEventId(eventId)))
            throw new ProviderRequestException("A SproutsData event ID must be numeric and requires a streaming run reference.", 422);
        if (eventId is null && runId is not null && runId == receiptRun && String(receipt, "last_event_id") is { } previous && ValidEventId(previous))
            eventId = previous;
        if (hasCursor && operation is not ("list" or "results") || limit is not null && operation is not ("list" or "results" or "run"))
            throw new ProviderRequestException("SproutsData cursors apply to list and results; limit applies to list, results and run.", 422);
        if (!hasCursor && operation == "results" && runId == receiptRun) cursor = String(receipt, "next_cursor");
        if (cursor?.Length > 8192) throw new ProviderRequestException("SproutsData cursors may be at most 8192 characters.", 422);

        if (starting)
        {
            var query = TakeString("query") ?? AgentResponses.LatestText(request);
            if (string.IsNullOrWhiteSpace(query) || query.EnumerateRunes().Count() > 4000)
                throw new ProviderRequestException("SproutsData requires a text query of 1 to 4000 characters.", 422);
            body["query"] = Element(query);
            foreach (var (field, value) in body)
            {
                var valid = field switch
                {
                    "query" => true,
                    "category" => ReadString(value, field) is "company" or "person",
                    "effort" => ReadString(value, field) is "quick" or "basic" or "standard" or "detailed" or "maximum" or "auto"
                        or "minimal" or "low" or "medium" or "high" or "xhigh",
                    "criteria" => StringArray(value, 10),
                    "enrichments" => StringArray(value, 20),
                    "exclusion" => StringArray(value, 1000),
                    _ => false
                };
                if (!valid) throw new ProviderRequestException($"Invalid or unsupported SproutsData run field: {field}.", 422);
            }
        }
        else if (body.Count != 0) throw new ProviderRequestException("SproutsData start options require a new run.", 422);

        return new(operation, runId, eventId, cursor, limit, body);

        string? TakeString(string field) => body.Remove(field, out var item) && item.ValueKind != JsonValueKind.Null ? ReadString(item, field) : null;
    }

    private static bool StringArray(JsonElement value, int max) => value.ValueKind == JsonValueKind.Array
        && value.GetArrayLength() <= max && value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String);

    private static string ReadString(JsonElement value, string field) => value.ValueKind == JsonValueKind.String ? value.GetString()!
        : throw new ProviderRequestException($"SproutsData {field} must be a string.", 422);

    private static bool ValidRunId(string? id) => !string.IsNullOrWhiteSpace(id) && id is not ("." or "..")
        && !id.Any(c => char.IsControl(c) || c is '/' or '\\');

    private static bool ValidEventId(string id) => id.Length is > 0 and <= 64 && id.All(char.IsAsciiDigit);

    private static string PagePath(string path, string? cursor, int? limit)
    {
        var query = new List<string>(2);
        if (cursor is not null) query.Add("cursor=" + Uri.EscapeDataString(cursor));
        if (limit is { } count) query.Add("limit=" + count.ToString(CultureInfo.InvariantCulture));
        return query.Count == 0 ? path : $"{path}?{string.Join('&', query)}";
    }
}
