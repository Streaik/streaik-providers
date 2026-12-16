using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Octen;

internal sealed partial class OctenProvider : IResponsesProvider
{
    internal const string AgentReceipt = "octen_search_agent_task";
    internal const string AgentReceiptPrefix = "octen-task-";
    private static readonly HashSet<string> OperationControls = new(StringComparer.OrdinalIgnoreCase)
        { "messages", "stream", "tier", "tools", "tool_choice", "plan_id", "selections" };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunOperationAsync(request, headers, false, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseFailed failed) return failed.Response;
        }
        throw new JsonException("Octen did not complete the turn.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunOperationAsync(request, headers, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunOperationAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model ?? "";
        if (!IsOperation(model)) throw new ProviderRequestException("Unknown Octen operation.", 404);
        if (request.PreviousResponseId is not null || request.Conversation is not null || request.Background == true || request.Tools?.Any() == true)
            throw new ProviderRequestException("Octen operations take conversation messages and native options, not stored Responses IDs, background mode, or client tools.", 422);

        var answer = model == "answer";
        var research = model.StartsWith("research/", StringComparison.Ordinal);
        var tier = answer ? null : model[(model.IndexOf('/') + 1)..];
        var path = answer ? "answer" : research ? "v1/research" : "v1/agent";
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, OperationControls);
        if (tier is not null) payload["tier"] = Element(tier);
        payload["stream"] = Element(!answer || stream);
        var messages = OperationMessages(request);
        var question = messages.LastOrDefault(message => message.role == "user");
        if (string.IsNullOrWhiteSpace(question.content)) throw new ProviderRequestException("Octen requires a user question.");

        var wire = new AgentResponses(model, Id);
        if (research)
        {
            payload["messages"] = Element(new[] { question });
            if (!string.IsNullOrWhiteSpace(request.Instructions)) DefaultOption("extra_context", request.Instructions);
            if (!ApplyResearchForm(request, tier!, payload))
            {
                // A declined or cancelled form is terminal and does not start another paid request.
                yield return wire.Created();
                yield return wire.Finished(new { status = "cancelled" });
                yield break;
            }
        }
        else
        {
            if (!answer)
            {
                var nativeTask = StringFormat(payload, "previous_task_id");
                var receiptTask = AgentWireMetadata.Continuation(request, Id, AgentReceipt, AgentReceiptPrefix, "task_id");
                var previous = nativeTask ?? receiptTask;
                if (previous is not null)
                {
                    if (!ValidTaskId(previous)) throw new ProviderRequestException("Invalid Octen previous_task_id.");
                    payload["previous_task_id"] = Element(previous);
                    messages = [.. messages.Where(message => message.role == "system"), question];
                }
                if (request.Text is { } text && Property(Element(text), "format") is { ValueKind: JsonValueKind.Object } format
                    && String(format, "type") == "json_schema" && Property(format, "schema") is { ValueKind: JsonValueKind.Object } schema)
                    DefaultOption("response_format", new { type = "json_schema", schema });
            }
            payload["messages"] = Element(messages);
        }

        var key = ApiKey();
        using var client = CreateClient();
        if (answer && !stream)
        {
            var (raw, _) = await NativeHttp.PostJsonAsync(client, path, payload, NativeHttp.Bearer(key), headers, Json, ct);
            CheckNativeError(raw, key);
            var safe = SafeOperation(raw, key);
            var message = Property(Array(Property(safe, "choices")).FirstOrDefault(), "message");
            if (String(message, "content") is { Length: > 0 } content)
                wire.Add(wire.Message(content, Citations(content, Array(Property(message, "annotations")), Array(Property(safe, "references")))));
            yield return wire.Finished(safe, OperationUsage(Property(safe, "meta")));
            yield break;
        }

        yield return wire.Created();
        var textIndex = -1;
        var textBuffer = new StringBuilder();
        var annotations = new List<JsonElement>();
        var references = new List<JsonElement>();
        var searchReferences = new List<JsonElement>();
        var html = new StringBuilder();
        var metadata = new Dictionary<string, object>();
        var progress = new List<JsonElement>();
        string? error = null;
        string? agentTask = null;
        bool finished = false;
        bool retryWithoutForm;
        do
        {
            retryWithoutForm = false;
            await foreach (var frame in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, JsonElement>(client, path, payload,
                NativeHttp.Bearer(key), headers, Json, _ => false, ct))
            {
                CheckNativeError(frame, key);
                var safe = SafeOperation(frame, key);
                var type = String(safe, "type");
                if (String(safe, "request_id") is { } requestId) metadata["request_id"] = requestId;
                if (!research && !answer && agentTask is null && String(safe, "task_id") is { } task && ValidTaskId(task))
                {
                    agentTask = task;
                    metadata["task_id"] = task;
                    foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, AgentReceiptPrefix + task, AgentReceipt, Element(new { task_id = task }))))
                        yield return part;
                }

                if (type == "plan" && Property(Property(safe, "plan"), "requires_selection").ValueKind == JsonValueKind.True)
                {
                    if (payload.GetValueOrDefault("skip_plan_confirm").ValueKind != JsonValueKind.False || payload.ContainsKey("plan_id"))
                        throw new JsonException("Octen unexpectedly paused the research task.");
                    if (ResearchForm(safe, tier!) is { } form)
                    {
                        foreach (var part in wire.Function(form)) yield return part;
                        yield return wire.Finished(new { status = "input_required", plan_id = String(safe, "plan_id") });
                        yield break;
                    }
                    // If the plan cannot be represented by a simple form, run straight through.
                    payload["skip_plan_confirm"] = Element(true);
                    retryWithoutForm = true;
                    progress.Clear();
                    break;
                }

                if (type == "content")
                {
                    var delta = Property(Array(Property(safe, "choices")).FirstOrDefault(), "delta");
                    annotations.AddRange(Array(Property(delta, "annotations")));
                    if (String(delta, "content") is { Length: > 0 } text)
                    {
                        if (textIndex < 0)
                        {
                            textIndex = wire.NextIndex;
                            foreach (var part in wire.StartText()) yield return part;
                        }
                        textBuffer.Append(text);
                        yield return wire.TextDelta(textIndex, text);
                    }
                }
                else if (type == "html_delta") html.Append(String(Property(safe, "html_delta"), "delta"));
                else if (type == "usage" && Property(safe, "meta") is { ValueKind: JsonValueKind.Object } meta) metadata["meta"] = meta;
                else if (type is not ("finish" or "html" or "error") && progress.Count < 200) progress.Add(safe);

                if (type == "search_done")
                {
                    references.AddRange(Array(Property(safe, "references")));
                    if (research) searchReferences.AddRange(Array(Property(safe, "search_results")).SelectMany(group => Array(Property(group, "results"))));
                }
                else if (type == "brief") references.AddRange(Array(Property(Property(safe, "brief"), "references")));

                var status = String(safe, "status");
                var finishReason = String(Array(Property(safe, "choices")).FirstOrDefault(), "finish_reason");
                if (type == "error" || status is "failed" or "cancelled" || finishReason == "error" || Property(safe, "error").ValueKind == JsonValueKind.Object)
                {
                    error = NativeVideoMedia.Failure(safe, key, String(safe, "msg") ?? "Octen did not complete the turn.");
                    break;
                }
                if (type is "finish" or "usage" || status == "succeeded") finished = true;
            }
        } while (retryWithoutForm);

        if (progress.Count > 0) metadata["events"] = progress;
        if (html.Length > 0) metadata["html"] = html.ToString();
        if (textIndex >= 0)
        {
            var text = textBuffer.ToString();
            if (references.Count == 0 && searchReferences.Count > 0)
                references.AddRange(searchReferences.Select((item, index) => Element(new { index = index + 1, url = String(item, "url"), title = String(item, "title") })));
            foreach (var part in wire.EndText(textIndex, text, Citations(text, annotations, references))) yield return part;
        }
        var usage = metadata.TryGetValue("meta", out var usageMeta) && usageMeta is JsonElement rawMeta ? OperationUsage(rawMeta) : null;
        if (!finished || error is not null) yield return wire.Failed(metadata, error ?? "Octen's stream ended before the turn completed.", usage);
        else yield return wire.Finished(metadata, usage);

        void DefaultOption<T>(string field, T value) => payload.TryAdd(field, Element(value));
    }

    private static JsonElement SafeOperation(JsonElement value, string key) => Safe(AgentWireMetadata.Safe(value), key);
    private static bool ValidTaskId(string? id) => NativeVideoMedia.ValidId(id);

    private static List<OperationMessage> OperationMessages(ResponseRequest request)
    {
        var messages = new List<OperationMessage>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) messages.Add(new("system", request.Instructions));
        if (request.Input?.Text is { } input) messages.Add(new("user", input));
        foreach (var item in request.Input?.Items?.OfType<ResponseInputMessage>() ?? [])
        {
            var role = item.Role switch { ResponseRole.User => "user", ResponseRole.Assistant => "assistant", _ => "system" };
            var content = item.Content.Text ?? string.Concat((item.Content.Parts ?? []).Select(part => part switch
            {
                InputTextPart text => text.Text,
                OutputTextPart text => text.Text,
                _ => throw new ProviderRequestException("Octen answer and research operations accept text messages only.", 422)
            }));
            if (!string.IsNullOrWhiteSpace(content)) messages.Add(new(role, content));
        }
        return messages;
    }

    private readonly record struct OperationMessage(string role, string content);

    private static ResponseUsage? OperationUsage(JsonElement meta)
    {
        var usage = Property(meta, "usage");
        if (Property(usage, "prompt_tokens").ValueKind != JsonValueKind.Number && Property(usage, "completion_tokens").ValueKind != JsonValueKind.Number)
            return null;
        var input = Integer(usage, "prompt_tokens") ?? 0;
        var output = Integer(usage, "completion_tokens") ?? 0;
        return new() { InputTokens = input, OutputTokens = output, TotalTokens = Integer(usage, "total_tokens") ?? input + output };
    }

    private static int? Integer(JsonElement body, string field)
        => Property(body, field) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var result) ? result : null;

    private static object[] Citations(string text, IEnumerable<JsonElement> annotations, IEnumerable<JsonElement> references)
    {
        var citations = new List<object>();
        foreach (var annotation in annotations.Select(item => Property(item, "url_citation")))
            Add(annotation, Integer(annotation, "start_index"), Integer(annotation, "end_index"));
        if (citations.Count == 0)
        {
            var byNumber = new Dictionary<int, JsonElement>();
            foreach (var reference in references)
                if ((Integer(reference, "num") ?? Integer(reference, "index")) is { } index) byNumber.TryAdd(index, reference);
            foreach (Match match in Regex.Matches(text, @"\[\^([0-9]+)\]"))
                if (int.TryParse(match.Groups[1].ValueSpan, out var index) && byNumber.TryGetValue(index, out var reference))
                    Add(reference, match.Index, match.Index + match.Length);
        }
        return [.. citations];

        void Add(JsonElement item, int? start, int? end)
        {
            if (start is >= 0 && end >= start && end <= text.Length && String(item, "url") is { } url
                && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
                citations.Add(new { type = "url_citation", url, title = String(item, "title") ?? url, start_index = start, end_index = end });
        }
    }
}
