using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Softref;

public static class SoftrefRegistration
{
    public static IServiceCollection AddSoftref(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SoftrefProvider.Id, "https://api.softref.com/v1/");
        services.AddHttpClient(SoftrefProvider.Catalog, client => client.BaseAddress = new("https://openrouter.com/api/v1/"))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        return services.AddProvider<SoftrefProvider>(SoftrefProvider.Id);
    }
}

internal sealed class SoftrefProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "softref", Catalog = "softref-catalog", SessionTool = "create_softref_session", ReceiptPrefix = "softref-session-";
    private const int MaxTurnChars = 4_000_000;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "system", "stream", "id", "sessionId", "session_id", "input", "messages", "role", "content" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        // The legacy adapter uses OpenRouter's public text-model listing, not Softref authentication.
        using var client = clients.CreateClient(Catalog);
        var result = await NativeHttp.GetAsync<JsonElement>(client, "models?output_modalities=text", _ => { }, ct);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Array(Property(result, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model || !Array(Property(Property(item, "architecture"), "output_modalities"))
                .Any(mode => mode.ValueKind == JsonValueKind.String && string.Equals(mode.GetString(), "text", StringComparison.OrdinalIgnoreCase))
                || !seen.Add(model)) continue;
            yield return new() { Id = model, Name = String(item, "name") ?? model, OwnedBy = model.Split('/', 2)[0].TrimStart('~'),
                Type = "language", Tags = ["agent"], Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Integer(item, "context_length"), MaxTokens = Integer(Property(item, "top_provider"), "max_completion_tokens") };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
            if (part is ResponseCompleted { Response: { } completed }) return completed;
            else if (part is ResponseFailed { Response: { } failed }) return failed;
        throw new IOException("Softref did not return a terminal event.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Model)) throw new ProviderRequestException("Softref requires a model.");
        var latest = AgentResponses.LatestText(request);
        if (string.IsNullOrWhiteSpace(latest)) throw new ProviderRequestException("Softref requires a nonempty user turn.");
        var options = AgentWireMetadata.ScopedOptions(request, Id, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var receipt = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "session_id");
        var session = SessionOption(options, "session_id") ?? SessionOption(options, "sessionId") ?? SessionOption(options, "id") ?? String(receipt, "session_id");
        if (session is not null && !NativeVideoMedia.ValidId(session)) throw new ProviderRequestException("Invalid Softref session ID.");
        var payload = options.Where(pair => !Reserved.Contains(pair.Key)).ToDictionary();
        NativeMediaOptions.Set(payload, "model", request.Model);
        if (!string.IsNullOrWhiteSpace(request.Instructions)) NativeMediaOptions.Set(payload, "system", request.Instructions);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var auth = NativeHttp.Bearer(key);
        JsonElement Safe(JsonElement raw) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(raw), key);
        var created = session is null;
        JsonElement? sessionRaw = null;
        if (created)
        {
            var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "sessions", payload, auth, headers, Json, ct);
            session = String(raw, "id") ?? String(raw, "session_id") ?? String(raw, "sessionId");
            if (!NativeVideoMedia.ValidId(session)) throw new JsonException("Softref returned an invalid session ID.");
            sessionRaw = Safe(raw);
        }
        var sessionPath = $"sessions/{Uri.EscapeDataString(session!)}";
        var message = await PostAsync("messages", new { role = "user", content = latest });
        var run = await PostAsync("run", new { });
        using var streamRequest = new HttpRequestMessage(HttpMethod.Get, $"{sessionPath}/stream");
        auth(streamRequest.Headers);
        streamRequest.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(streamRequest, headers);
        using var upstream = await NativeHttp.SendAsync(client, streamRequest, ct);

        var wire = new AgentResponses(request.Model, Id);
        yield return wire.Created();
        if (created)
        {
            var handle = JsonSerializer.SerializeToElement(new { session_id = session, sessionId = session, session = sessionRaw }, Json);
            foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, ReceiptPrefix + session, SessionTool, handle, new { model = request.Model }))) yield return part;
        }

        var frames = new List<object>();
        var rawChars = 0;
        var truncated = false;
        var text = new StringBuilder();
        var thought = new StringBuilder();
        int? textIndex = null, thoughtIndex = null;
        var active = new List<ToolActivity>();
        var terminal = default(JsonElement);
        string? error = null;
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(upstream, ct))
        {
            if (data == "[DONE]") break;
            JsonElement raw;
            try { raw = JsonSerializer.Deserialize<JsonElement>(data, Json); }
            catch (JsonException) { raw = JsonSerializer.SerializeToElement(data, Json); }
            var kind = name ?? String(raw, "event") ?? String(raw, "type") ?? "message";
            var safe = Safe(raw);
            if (!truncated && rawChars + data.Length <= MaxTurnChars && frames.Count < 4096)
            {
                frames.Add(new { @event = kind, data = safe });
                rawChars += data.Length;
            }
            else truncated = true;

            switch (kind)
            {
                case "content_delta" when (String(safe, "text") ?? String(safe, "delta") ?? String(safe, "content")) is { Length: > 0 } delta:
                    if (textIndex is null)
                    {
                        textIndex = wire.NextIndex;
                        foreach (var part in wire.StartText()) yield return part;
                    }
                    Append(text, delta);
                    yield return wire.TextDelta(textIndex.Value, delta);
                    break;
                case "thinking_delta" or "reasoning_delta" when (String(safe, "text") ?? String(safe, "delta") ?? String(safe, "thinking")) is { Length: > 0 } delta:
                    if (thoughtIndex is null)
                    {
                        thoughtIndex = wire.NextIndex;
                        yield return wire.StartReasoning();
                    }
                    Append(thought, delta);
                    yield return wire.ReasoningDelta(thoughtIndex.Value, delta);
                    break;
                case "tool_started" or "tool_completed" or "tool_failed":
                {
                    var nativeName = String(safe, "name") ?? String(safe, "tool") ?? String(safe, "tool_name") ?? "softref_tool";
                    var nativeId = String(safe, "id") ?? String(safe, "tool_call_id") ?? String(safe, "toolCallId");
                    var pending = kind == "tool_started" ? null : active.FirstOrDefault(item => nativeId is not null
                        ? item.NativeId == nativeId : string.Equals(item.NativeName, nativeName, StringComparison.OrdinalIgnoreCase));
                    if (pending is null)
                    {
                        var input = Property(safe, "input");
                        if (input.ValueKind == JsonValueKind.Undefined) input = Property(safe, "arguments");
                        if (input.ValueKind == JsonValueKind.Undefined) input = safe;
                        var toolName = string.Concat(nativeName.Take(64).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
                        var call = AgentWireMetadata.Activity(Id, $"softref-tool-{Guid.NewGuid():N}", toolName, safe, input);
                        call.Status = "in_progress";
                        call.Output = null;
                        pending = new ToolActivity(nativeId, nativeName, wire.NextIndex, call);
                        active.Add(pending);
                        yield return wire.StartTool(call);
                    }
                    if (kind != "tool_started")
                    {
                        active.Remove(pending);
                        yield return wire.EndTool(pending.Index, ToolResult(pending.Call, safe, kind == "tool_failed"));
                    }
                    break;
                }
                case "session_completed" or "session_idle":
                    terminal = safe;
                    break;
                case "error" or "session_error" or "session_failed":
                    terminal = safe;
                    error = ProviderErrorText.Sanitize(String(Property(safe, "error"), "message") ?? String(safe, "error")
                        ?? String(safe, "message") ?? String(safe, "detail"), [key]) ?? "Softref did not complete the turn.";
                    break;
                default:
                    yield return wire.InProgress(new { session_id = session, @event = kind, data = safe });
                    break;
            }
            if (terminal.ValueKind != JsonValueKind.Undefined) break;
        }

        if (thoughtIndex is { } reason) foreach (var part in wire.EndReasoning(reason, thought.ToString())) yield return part;
        if (textIndex is { } output) foreach (var part in wire.EndText(output, text.ToString())) yield return part;
        foreach (var pending in active)
            yield return wire.EndTool(pending.Index, ToolResult(pending.Call, JsonSerializer.SerializeToElement(new { message = "Softref returned no tool result." }, Json), true));
        var metadata = new { session_id = session, created, session = sessionRaw, message, run, events = frames, events_truncated = truncated,
            terminal = terminal.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : terminal };
        var usage = Usage(terminal);
        if (terminal.ValueKind == JsonValueKind.Undefined) error = "Softref stream ended without a terminal event.";
        if (error is not null) yield return wire.Failed(metadata, error, usage);
        else yield return wire.Finished(metadata, usage);

        async Task<JsonElement?> PostAsync(string endpoint, object body)
        {
            using var outbound = NativeHttp.Post($"{sessionPath}/{endpoint}", body, auth, headers, Json, "application/json");
            using var response = await NativeHttp.SendAsync(client, outbound, ct);
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            return bytes.Length == 0 ? null : Safe(JsonSerializer.Deserialize<JsonElement>(bytes, Json));
        }
    }

    private static string? SessionOption(Dictionary<string, JsonElement> options, string name)
    {
        if (!options.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new ProviderRequestException($"Softref {name} must be a string.");
        return value.GetString();
    }

    private static ResponseMcpCallItem ToolResult(ResponseMcpCallItem call, JsonElement data, bool failed)
    {
        var result = Property(data, "output");
        if (result.ValueKind == JsonValueKind.Undefined) result = Property(data, "result");
        return new() { Id = call.Id, Name = call.Name, ServerLabel = Id, Arguments = call.Arguments,
            Status = failed ? "failed" : "completed", Output = failed ? null : result.ValueKind == JsonValueKind.Undefined ? data : result,
            Error = failed ? data : null };
    }

    private static ResponseUsage? Usage(JsonElement frame)
    {
        var raw = Property(frame, "usage");
        if (raw.ValueKind != JsonValueKind.Object) return null;
        var input = Integer(raw, "input_tokens") ?? Integer(raw, "inputTokens");
        var output = Integer(raw, "output_tokens") ?? Integer(raw, "outputTokens");
        var total = Integer(raw, "total_tokens") ?? Integer(raw, "totalTokens");
        if (total is null && (input is not null || output is not null) && (long)(input ?? 0) + (output ?? 0) <= int.MaxValue)
            total = (input ?? 0) + (output ?? 0);
        return new() { InputTokens = input, OutputTokens = output, TotalTokens = total };
    }

    private static void Append(StringBuilder target, string delta)
    {
        if (target.Length + delta.Length > MaxTurnChars) throw new IOException("Softref output exceeds the size limit.");
        target.Append(delta);
    }

    private static int? Integer(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out var number) && number >= 0 ? number : null;

    private sealed record ToolActivity(string? NativeId, string NativeName, int Index, ResponseMcpCallItem Call);
}
