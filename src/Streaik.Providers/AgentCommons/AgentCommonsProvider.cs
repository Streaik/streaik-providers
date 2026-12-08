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

namespace Streaik.Providers.AgentCommons;

public static class AgentCommonsRegistration
{
    public static IServiceCollection AddAgentCommons(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AgentCommonsProvider.Id, "https://api.agentcommons.io/v1/");
        return services.AddProvider<AgentCommonsProvider>(AgentCommonsProvider.Id);
    }
}

internal sealed class AgentCommonsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "agentcommons";
    internal const string SessionTool = "agentcommons_session";
    internal const string ReceiptPrefix = "agentcommons-session-";
    private static readonly HashSet<string> RunControls = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "agentId" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "agents", headers => headers.Authorization = new("Bearer", key), ct);
        var data = Data(raw);
        if (Failed(raw) || data.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid AgentCommons agent catalog.");
        foreach (var agent in data.EnumerateArray())
            if (String(agent, "id") is { } id && ValidAgent(id))
                yield return new() { Id = id, Name = String(agent, "name") ?? id, Description = String(agent, "description"),
                    OwnedBy = "AgentCommons", Type = "language", Tags = ["agent"] };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (agent, body) = Payload(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await MediaHttp.SendAsync(client, HttpMethod.Post, "agents/run", JsonContent.Create(body, options: Json), "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var data = Data(raw);
        if (Failed(raw) || Failed(data)) throw new IOException("AgentCommons run failed.");
        var session = RequiredString(data, "sessionId");
        var output = new AgentResponses(agent, Id);
        var safe = Safe(raw, key);
        output.Add(output.Message(String(Data(safe), "content") ?? throw new JsonException("AgentCommons run requires content.")));
        output.Add(Receipt(agent, session, safe));
        return output.Complete(new { agentId = agent, sessionId = session, raw = safe }, Usage(data));
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (agent, body) = Payload(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, "agents/run/stream") { Content = JsonContent.Create(body, options: Json) };
        message.Headers.Accept.ParseAdd("text/event-stream");
        message.Headers.Authorization = new("Bearer", key);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var output = new AgentResponses(agent, Id);
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var textIndex = -1;
        var reasoningIndex = -1;
        var activeTools = new List<ActiveTool>();
        var events = new List<JsonElement>();
        var session = body.TryGetValue("sessionId", out var preceding) ? preceding.GetString() : null;

        yield return output.Created();
        await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (string.IsNullOrWhiteSpace(frame.Data)) continue;
            if (frame.Data == "[DONE]") break;
            using var document = JsonDocument.Parse(frame.Data);
            var raw = document.RootElement;
            var data = Data(raw);
            if (data.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid AgentCommons SSE event.");
            var safe = Safe(raw, key);
            var safeData = Data(safe);
            events.Add(safe);
            session = String(data, "sessionId") ?? session;
            var type = String(data, "type") ?? frame.EventType;
            if (type != "toolEnd" && (Failed(raw) || Failed(data) || type is "error" or "failed" or "cancelled" or "cli_tool_request"))
            {
                yield return output.Failed(new { agentId = agent, sessionId = session, raw = safe, events }, type == "cli_tool_request"
                    ? "AgentCommons requires a caller-executed CLI tool; the gateway does not execute it." : "AgentCommons run failed.");
                yield break;
            }

            switch (type)
            {
                case "token":
                    var delta = String(safeData, "content") ?? throw new JsonException("AgentCommons token requires content.");
                    if (String(data, "phase") == "commentary")
                    {
                        if (reasoningIndex < 0)
                        {
                            reasoningIndex = output.NextIndex;
                            yield return output.StartReasoning();
                        }
                        reasoning.Append(delta);
                        yield return output.ReasoningDelta(reasoningIndex, delta);
                    }
                    else
                    {
                        if (textIndex < 0)
                        {
                            textIndex = output.NextIndex;
                            foreach (var part in output.StartText()) yield return part;
                        }
                        text.Append(delta);
                        yield return output.TextDelta(textIndex, delta);
                    }
                    break;
                case "toolStart":
                    var name = RequiredString(safeData, "toolName");
                    var nativeId = String(data, "toolCallId") ?? String(data, "callId");
                    var args = Property(safeData, "args");
                    var item = new ResponseMcpCallItem { Id = $"agentcommons-tool-{Guid.NewGuid():N}", Name = name, ServerLabel = Id,
                        Arguments = args.ValueKind == JsonValueKind.Undefined ? "{}" : args.GetRawText(), Status = "in_progress" };
                    activeTools.Add(new(nativeId, output.NextIndex, item));
                    yield return output.StartTool(item);
                    break;
                case "toolEnd":
                    var tool = RequiredString(safeData, "toolName");
                    var endedId = String(data, "toolCallId") ?? String(data, "callId");
                    var match = activeTools.FindIndex(active => active.Item.Name == tool && (endedId is null || active.NativeId == endedId));
                    var failed = Property(data, "isError").ValueKind == JsonValueKind.True || Failed(data) || Failed(raw);
                    if (match < 0)
                    {
                        foreach (var part in output.Tool(AgentWireMetadata.Activity(Id, $"agentcommons-tool-{Guid.NewGuid():N}", tool, safe, failed: failed)))
                            yield return part;
                    }
                    else
                    {
                        var active = activeTools[match];
                        activeTools.RemoveAt(match);
                        active.Item.Output = failed ? null : safe;
                        active.Item.Error = failed ? safe : null;
                        active.Item.Status = failed ? "failed" : "completed";
                        yield return output.EndTool(active.Index, active.Item);
                    }
                    break;
                case "final":
                    session = RequiredString(data, "sessionId");
                    var final = String(safeData, "content") ?? throw new JsonException("AgentCommons final event requires content.");
                    if (reasoningIndex >= 0)
                        foreach (var part in output.EndReasoning(reasoningIndex, reasoning.ToString())) yield return part;
                    if (textIndex >= 0)
                        foreach (var part in output.EndText(textIndex, text.ToString())) yield return part;
                    else if (final.Length > 0)
                        foreach (var part in output.Text(final)) yield return part;
                    foreach (var part in output.Tool(Receipt(agent, session, safe))) yield return part;
                    yield return output.Finished(new { agentId = agent, sessionId = session, raw = safe, events }, Usage(data));
                    yield break;
            }
        }
        throw new EndOfStreamException("AgentCommons stream ended before the final event.");
    }

    private static (string Agent, Dictionary<string, JsonElement> Body) Payload(ResponseRequest request)
    {
        var agent = request.Model;
        if (agent is null || !ValidAgent(agent)) throw new ProviderRequestException("Expected an AgentCommons agent id.");
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } option ? option.GetString() : request.ToolChoice as string;
        if (request.Tools?.Count > 0 || request.ToolChoice is not null && choice is not ("auto" or "none") || request.Text is not null
            || request.TopP is not null || request.Temperature is not (null or 1))
            throw new ProviderRequestException("AgentCommons uses its configured tools and generation settings.", 422);
        if (request.PreviousResponseId is not null) throw new ProviderRequestException("Continue an AgentCommons turn using its native sessionId.", 422);

        var native = NativeMediaOptions.Read(Id, request.AdditionalProperties, RunControls);
        NativeMediaOptions.Set(native, "agentId", agent);
        var session = native.Keys.FirstOrDefault(name => name.Equals("sessionId", StringComparison.OrdinalIgnoreCase));
        if (session is not null)
        {
            if (native[session].ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(native[session].GetString()))
                throw new ProviderRequestException("AgentCommons sessionId must be a non-empty string.");
            NativeMediaOptions.Set(native, "sessionId", native[session].GetString());
        }
        else if (AgentWireMetadata.Continuation(request, Id, SessionTool, ReceiptPrefix, "sessionId") is { } continuation)
        {
            if (AgentWireMetadata.Continuation(request, Id, SessionTool, ReceiptPrefix, "agentId") != agent)
                throw new ProviderRequestException("The AgentCommons session belongs to a different agent.", 422);
            NativeMediaOptions.Set(native, "sessionId", continuation);
        }

        if (!native.ContainsKey("cliContext") && !string.IsNullOrWhiteSpace(request.Instructions))
            NativeMediaOptions.Set(native, "cliContext", request.Instructions);
        if (!native.ContainsKey("messages"))
        {
            var items = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().ToArray();
            if (native.ContainsKey("sessionId"))
                items = items.LastOrDefault(item => item.Role == ResponseRole.User) is { } latest ? [latest] : [];
            var messages = new List<object>();
            foreach (var item in items)
            {
                if (item.Role is not (ResponseRole.User or ResponseRole.Assistant or ResponseRole.System or ResponseRole.Developer)) continue;
                var text = item.Content.Text ?? string.Join('\n', (item.Content.Parts ?? []).Select(part => part switch
                {
                    InputTextPart input => input.Text,
                    OutputTextPart output => output.Text,
                    _ => throw new ProviderRequestException("AgentCommons file inputs require native attachment IDs.", 422)
                }));
                if (!string.IsNullOrWhiteSpace(text)) messages.Add(new { role = item.Role.ToString().ToLowerInvariant(), content = text });
            }
            if (messages.Count == 0 && !string.IsNullOrWhiteSpace(request.Input?.Text))
                messages.Add(new { role = "user", content = request.Input.Text });
            NativeMediaOptions.Set(native, "messages", messages);
        }
        if (native["messages"].ValueKind != JsonValueKind.Array || native["messages"].GetArrayLength() == 0)
            throw new ProviderRequestException("AgentCommons requires non-empty messages or a user prompt.");
        return (agent, native);
    }

    private static bool ValidAgent(string id) => id.Length is > 0 and <= 512 && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
    private static JsonElement Data(JsonElement raw) => Property(raw, "data") is { ValueKind: not JsonValueKind.Undefined } data ? data : raw;
    private static bool Failed(JsonElement raw) => Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
        || String(raw, "type") is "error" or "failed" or "cancelled";
    private static string RequiredString(JsonElement raw, string field) => String(raw, field) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value)
        ? value : throw new JsonException($"AgentCommons response requires '{field}'.");
    private static JsonElement Safe(JsonElement raw, string key) => AgentWireMetadata.Safe(NativeMediaOptions.SafeResult(raw, key));

    private static ResponseMcpCallItem Receipt(string agent, string session, JsonElement raw)
        => AgentWireMetadata.Activity(Id, ReceiptPrefix + Guid.NewGuid().ToString("N"), SessionTool,
            JsonSerializer.SerializeToElement(new { agentId = agent, sessionId = session, raw }, Json), new { agentId = agent, sessionId = session });

    private static ResponseUsage? Usage(JsonElement data)
    {
        var usage = Property(data, "usage");
        if (usage.ValueKind != JsonValueKind.Object) return null;
        var input = Count("inputTokens", "input_tokens", "promptTokens", "prompt_tokens");
        var output = Count("outputTokens", "output_tokens", "completionTokens", "completion_tokens");
        var total = Count("totalTokens", "total_tokens") ?? (input is { } i && output is { } o && i <= int.MaxValue - o ? i + o : null);
        return new() { InputTokens = input, OutputTokens = output, TotalTokens = total };

        int? Count(params string[] names)
        {
            foreach (var name in names)
                if (Property(usage, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var count) && count >= 0)
                    return count;
            return null;
        }
    }

    private sealed record ActiveTool(string? NativeId, int Index, ResponseMcpCallItem Item);
}
