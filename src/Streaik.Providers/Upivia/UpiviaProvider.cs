using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Upivia;

public static class UpiviaRegistration
{
    public static IServiceCollection AddUpivia(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, UpiviaProvider.Id, "https://www.upivia.com/api/v1/");
        return services.AddProvider<UpiviaProvider>(UpiviaProvider.Id);
    }
}

internal sealed class UpiviaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "upivia", SessionTool = "upivia_session", ReceiptPrefix = "upivia-session-";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "agent_id", "model", "stream", "session_id", "sessions", "agent", "tools", "tool_choice" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var data = Property(await SendJsonAsync(client, HttpMethod.Get, "agents", null, key, ct), "agents");
        if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Upivia returned no agents array.");
        foreach (var row in data.EnumerateArray())
            if (String(row, "id") is { } agent && ValidId(agent))
                yield return new() { Id = agent, Name = String(row, "name") ?? agent,
                    Description = String(row, "description"), Type = "chat", OwnedBy = "Upivia", Tags = ["agent"] };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseIncompleteEvent incomplete) return incomplete.Response;
            if (part is ResponseFailed failed) return failed.Response;
        }
        throw new EndOfStreamException("Upivia did not finish the turn.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (agent, sessionId, body, create) = Prepare(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var session = sessionId is null
            ? await SendJsonAsync(client, HttpMethod.Post, "chat/sessions", create, key, ct)
            : await SendJsonAsync(client, HttpMethod.Get, $"chat/sessions/{Uri.EscapeDataString(sessionId)}", null, key, ct);
        var returnedId = String(session, "id");
        if (!ValidId(returnedId) || sessionId is not null && sessionId != returnedId)
            throw new JsonException("Upivia returned an invalid or mismatched session identity.");
        sessionId = returnedId!;
        if (String(session, "agent_id") != agent)
            throw new ProviderRequestException("Upivia session belongs to a different agent.", 422);
        if (Property(session, "closed_at").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ProviderRequestException("Upivia session is closed.", 422);
        NativeMediaOptions.Set(body, "sessionId", sessionId);

        // A turn may execute paid actions. Do not retry this POST, including on a broken event stream.
        using var turn = new HttpRequestMessage(HttpMethod.Post, "chat/turn") { Content = JsonContent.Create(body, options: Json) };
        turn.Headers.Authorization = new("Bearer", key);
        turn.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await NativeHttp.SendAsync(client, turn, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new JsonException("Expected an Upivia event stream.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);

        var wire = new AgentResponses(agent, Id);
        var receiptId = ReceiptPrefix + Guid.NewGuid().ToString("N");
        var receipt = new { agent_id = agent, sessionId, session = Safe(session, key) };
        var receiptIndex = wire.NextIndex;
        yield return wire.Created();
        yield return wire.StartTool(new() { Id = receiptId, ServerLabel = Id, Name = SessionTool,
            Arguments = Element(new { agent_id = agent, sessionId }).GetRawText(), Status = "in_progress" });
        yield return wire.InProgress(receipt);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var planned = new Dictionary<string, (int Index, string Name, JsonElement Input)>(StringComparer.Ordinal);
        var events = new List<JsonElement>();
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        int? textIndex = null, reasoningIndex = null;
        var eventChars = 0;
        var waiting = false;
        ResponseUsage? usage = null;
        await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (string.IsNullOrWhiteSpace(frame.Data)) continue;
            if (frame.Data.Length > 1_000_000 || events.Count >= 2048 || (eventChars += frame.Data.Length) > 4_000_000)
                throw new IOException("Upivia event stream exceeds the gateway size limit.");
            var raw = JsonSerializer.Deserialize<JsonElement>(frame.Data, Json);
            if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Upivia events must be objects.");
            if (String(raw, "sessionId") is { } eventSession && eventSession != sessionId)
                throw new JsonException("Upivia event belongs to a different session.");
            var type = frame.EventType == "message" ? String(raw, "type") ?? frame.EventType : frame.EventType;
            var safe = Safe(raw, key);
            var nativeEvent = Element(new { @event = frame.EventType, data = safe });
            events.Add(nativeEvent);
            yield return wire.InProgress(new { sessionId, @event = nativeEvent });

            if (type is "error" or "failed" or "cancelled" || type is not ("tool_done" or "tool_pending") && Failed(raw))
            {
                yield return wire.EndTool(receiptIndex, Receipt());
                yield return wire.Failed(new { agent_id = agent, sessionId, receipt.session, events }, "Upivia did not complete the turn.", usage);
                yield break;
            }

            if (type == "thinking" && (String(safe, "delta") ?? String(safe, "text") ?? String(safe, "content")) is { } thought)
            {
                if (reasoningIndex is null)
                {
                    reasoningIndex = wire.NextIndex;
                    yield return wire.StartReasoning();
                }
                reasoning.Append(thought);
                yield return wire.ReasoningDelta(reasoningIndex.Value, thought);
            }
            else if (type == "message_delta" || type == "message" && textIndex is null && String(safe, "content") is not null)
            {
                var delta = String(safe, type == "message_delta" ? "delta" : "content") ?? throw new JsonException("Upivia text event has no text.");
                if (textIndex is null)
                {
                    textIndex = wire.NextIndex;
                    foreach (var part in wire.StartText()) yield return part;
                }
                text.Append(delta);
                yield return wire.TextDelta(textIndex.Value, delta);
            }
            else if (type is "tool_planned" or "tool_done")
            {
                var callId = String(safe, "tool_call_id") ?? String(safe, "request_id") ?? String(safe, "id");
                var name = String(safe, "tool_name");
                if (callId is null) continue;
                if (type == "tool_planned" && name is not null)
                {
                    var input = Property(safe, "arguments");
                    if (input.ValueKind == JsonValueKind.Undefined) input = Property(safe, "payload");
                    if (input.ValueKind == JsonValueKind.Undefined) continue;
                    if (!seen.Add(callId)) throw new JsonException("Upivia repeated a tool call ID.");
                    planned.Add(callId, (wire.NextIndex, name, input));
                    yield return wire.StartTool(new() { Id = callId, Name = name, ServerLabel = Id, Arguments = input.GetRawText(), Status = "in_progress" });
                }
                else if (type == "tool_done" && planned.Remove(callId, out var call))
                {
                    if (name is not null && name != call.Name) throw new JsonException("Upivia tool result does not match its call.");
                    yield return wire.EndTool(call.Index, AgentWireMetadata.Activity(Id, callId, call.Name, safe, call.Input,
                        Failed(raw) || String(raw, "status") == "blocked"));
                }
            }
            else if (type is "tool_pending" or "local_tools_pending") waiting = true;
            else if (type == "usage") usage = ReadUsage(raw) ?? usage;
            else if (type == "done")
            {
                waiting |= String(raw, "status") is "blocked" or "approval_required" || String(raw, "approval_id") is not null;
                usage = ReadUsage(raw) ?? usage;
                if (reasoningIndex is { } thoughtIndex)
                    foreach (var part in wire.EndReasoning(thoughtIndex, reasoning.ToString())) yield return part;
                if (textIndex is { } index)
                    foreach (var part in wire.EndText(index, text.ToString())) yield return part;
                yield return wire.EndTool(receiptIndex, Receipt());
                var metadata = new { agent_id = agent, sessionId, receipt.session, events, done = safe,
                    status = waiting ? "input_required" : "completed" };
                if (waiting) yield return wire.Incomplete(wire.Result("incomplete", metadata, usage));
                else yield return wire.Finished(metadata, usage);
                yield break;
            }
        }
        throw new EndOfStreamException("Upivia event stream ended before a done event.");

        ResponseMcpCallItem Receipt() => AgentWireMetadata.Activity(Id, receiptId, SessionTool, Element(receipt), new { agent_id = agent, sessionId });
    }

    private static (string Agent, string? SessionId, Dictionary<string, JsonElement> Body, Dictionary<string, JsonElement> Create) Prepare(ResponseRequest request)
    {
        var agent = request.Model;
        if (!ValidId(agent)) throw new ProviderRequestException("Use an Upivia model of the form upivia/{agentId}.");
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } option ? option.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none")
            || request.Text is not null || request.TopP is not null || request.Temperature is not (null or 1))
            throw new ProviderRequestException("Upivia uses the deployed agent's tools and generation settings.", 422);

        var body = AgentWireMetadata.ScopedOptions(request, Id, Reserved);
        if (body.Keys.Any(name => name != "sessionId" && name.Equals("sessionId", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("Use the Upivia sessionId field with its exact casing.");
        string? sessionId = null;
        if (body.TryGetValue("sessionId", out var sessionOption))
        {
            sessionId = sessionOption.ValueKind == JsonValueKind.String ? sessionOption.GetString() : null;
            if (!ValidId(sessionId)) throw new ProviderRequestException("Upivia sessionId is invalid.");
        }
        var prior = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "sessionId");
        if (prior.ValueKind == JsonValueKind.Undefined && request.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { } metadata)
            prior = Property(metadata, Id);
        if (prior.ValueKind == JsonValueKind.Object)
        {
            var priorId = String(prior, "sessionId");
            if (String(prior, "agent_id") != agent || !ValidId(priorId) || sessionId is not null && sessionId != priorId)
                throw new ProviderRequestException("Upivia history belongs to a different agent or session.");
            sessionId = priorId;
        }
        if (sessionId is null && request.Input?.Items?.OfType<ResponseInputMessage>().Any(item => item.Role == ResponseRole.Assistant) == true)
            throw new ProviderRequestException("Upivia history requires a session receipt or sessionId.");
        if (sessionId is null && body.ContainsKey("continue_from"))
            throw new ProviderRequestException("Upivia continue_from requires an existing sessionId.");

        Dictionary<string, JsonElement> create = new(StringComparer.Ordinal);
        if (body.Remove("session", out var sessionCreate))
        {
            if (sessionId is not null || sessionCreate.ValueKind != JsonValueKind.Object)
                throw new ProviderRequestException("Upivia session creation options must be an object and cannot continue an existing session.");
            if (sessionCreate.TryGetProperty("agent_id", out var selected) && (selected.ValueKind != JsonValueKind.String || selected.GetString() != agent))
                throw new ProviderRequestException("Upivia session agent_id must match the selected model.");
            create = NativeMediaOptions.ReadFlat(Id, sessionCreate.EnumerateObject().ToDictionary(field => field.Name, field => field.Value), Reserved);
            foreach (var name in create.Keys.Where(name => name.Equals("sessionId", StringComparison.OrdinalIgnoreCase)).ToArray()) create.Remove(name);
        }
        NativeMediaOptions.Set(create, "agent_id", agent);

        if (!body.ContainsKey("instructions") && !string.IsNullOrWhiteSpace(request.Instructions))
            NativeMediaOptions.Set(body, "instructions", request.Instructions);
        if (!body.ContainsKey("message") && !body.ContainsKey("content") && !body.ContainsKey("continue_from"))
        {
            var prompt = AgentResponses.LatestText(request);
            if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Upivia requires a user message, native content, or continue_from.");
            NativeMediaOptions.Set(body, "message", prompt);
        }
        return (agent!, sessionId, body, create);
    }

    private static async Task<JsonElement> SendJsonAsync(HttpClient client, HttpMethod method, string path, object? body, string key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", key);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var data = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return data.ValueKind == JsonValueKind.Object && !Failed(data) ? data : throw new JsonException("Invalid Upivia response.");
    }

    private static ResponseUsage? ReadUsage(JsonElement raw)
    {
        var data = Property(raw, "usage") is { ValueKind: JsonValueKind.Object } nested ? nested : raw;
        int? Count(params string[] fields)
        {
            foreach (var name in fields)
                if (Property(data, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) && count >= 0) return count;
            return null;
        }
        var input = Count("input_tokens", "prompt_tokens", "inputTokens", "promptTokens");
        var output = Count("output_tokens", "completion_tokens", "outputTokens", "completionTokens");
        var total = Count("total_tokens", "totalTokens");
        if (input is null && output is null && total is null) return null;
        return new() { InputTokens = input ?? 0, OutputTokens = output ?? 0,
            TotalTokens = total ?? (int)Math.Min((long)(input ?? 0) + (output ?? 0), int.MaxValue) };
    }

    private static bool ValidId(string? value) => value is { Length: > 0 and <= 256 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool Failed(JsonElement body) => String(body, "status") is "failed" or "cancelled"
        || Property(body, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);
    private static JsonElement Element(object value) => JsonSerializer.SerializeToElement(value, Json);
}
