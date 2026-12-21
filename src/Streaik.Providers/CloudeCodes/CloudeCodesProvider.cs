using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CloudeCodesRegistration
{
    public static IServiceCollection AddCloudeCodes(this IServiceCollection services) => CloudeCodesProvider.Register(services);
}

internal sealed class CloudeCodesProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "Cloude Codes", SessionTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "cloudecodes", SessionTool = "cloudecodes_session", ReceiptPrefix = "cloudecodes-session-";
    private const string Sessions = "v1/sessions";
    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();

    internal static IServiceCollection Register(IServiceCollection services) => Register<CloudeCodesProvider>(services, Id, "https://cloude.codes/");

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = Key();
        var (previous, text, replies) = ReadInput(request);
        var options = Options(request);
        if (replies.Length != 0 || options.ContainsKey("session_input"))
            throw new ProviderRequestException("Cloude Codes does not expose approvals or run-only cancellation.", 422);
        if (options.ContainsKey("session_id") || options.ContainsKey("session_reference"))
            throw new ProviderRequestException("Replay the protected Cloude Codes session receipt to continue.", 422);
        if (options.Keys.Any(x => x.Replace("_", "").Equals("apikey", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("Save the model API key in Cloude Codes BYOK settings and authenticate with the agent service token.", 422);

        var cursor = previous?.Active == true ? previous.Cursor : null;
        if (previous?.Active == true ? text is not null || cursor is null : text is null)
            throw new ProviderRequestException("Provide a new Cloude Codes message or replay an active receipt with a saved event cursor.", 422);

        using var client = Client();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        JsonElement creation = default;
        var session = previous?.Session;
        if (session is null)
        {
            // A prompt on create would enqueue work before the message stream is opened.
            options.Remove("prompt");
            if (request.Instructions is { } instructions) options.TryAdd("systemPrompt", Element(instructions));
            using var create = NativeHttp.Post(Sessions, options, NativeHttp.Bearer(key), EmptyHeaders, Json, "application/json");
            using var response = await NativeHttp.SendAsync(client, create, token);
            creation = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
            if (IsFalse(creation, "ok") || String(Property(creation, "session"), "id") is not { } id || !Identifier(id))
                throw new JsonException("Cloude Codes did not return a session ID.");
            session = id;
        }

        var path = Sessions + "/" + Uri.EscapeDataString(session);
        var wire = new AgentResponses(AgentModel, Id);
        var output = new TurnOutput(wire, key);
        var events = new HashSet<string>(StringComparer.Ordinal);
        if (cursor is not null) events.Add(cursor);
        var run = previous?.Active == true ? previous.Run : null;
        JsonElement result = default, artifacts = default;
        using var first = cursor is null
            ? NativeHttp.Post(path + "/messages/stream", new { prompt = text }, NativeHttp.Bearer(key), EmptyHeaders, Json, "text/event-stream")
            : SseGet(EventsPath(path, cursor), key);
        var opened = Receipt(session, cursor, true, run: run);
        // Never retry the POST, even if the connection closed before accepting headers.
        using var initial = await NativeHttp.SendAsync(client, first, token);
        if (initial.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new HttpRequestException("Cloude Codes did not return a message event stream.");
        yield return wire.Created();
        foreach (var part in wire.Tool(opened.Item)) yield return part;
        yield return wire.InProgress(new { session_id = session, raw = Safe(creation, key) });

        JsonElement exit = default;
        bool? success = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0 && cursor is null) break;
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(attempt), token);
            using var reconnect = attempt == 0 ? null : SseGet(EventsPath(path, cursor!), key);
            using var response = reconnect is null ? initial : await NativeHttp.SendAsync(client, reconnect, token);
            await using var stream = NativeHttp.ReadSseFramesAsync(response, token, dispatchTrailingFrame: false).GetAsyncEnumerator();
            while (await ReadNextAsync(stream, token))
            {
                var (eventName, eventId, payload) = stream.Current;
                if (payload == "[DONE]") break;
                var frame = JsonSerializer.Deserialize<JsonElement>(payload);
                var type = eventName is null or "message" ? String(frame, "type") : eventName;
                var sequence = Number(frame, "seq");
                var candidate = eventId is { Length: > 0 and <= 200 } ? eventId : sequence?.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (candidate is not null)
                {
                    if (!events.Add(candidate)) continue;
                    cursor = candidate;
                }
                var frameRun = String(frame, "runId") ?? String(frame, "run_id");
                if (run is not null && frameRun is not null && run != frameRun) continue;
                if (type is "session.run.queued" or "session.run.start" && Identifier(frameRun)) run ??= frameRun;
                yield return wire.InProgress(new { session_id = session, cursor, @event = type, raw = Safe(frame, key) }, includeOutput: false);
                if (type is "result.success" or "result.error" or "result.failure" || IsFalse(frame, "ok") || type == "error")
                {
                    result = frame;
                    if (type != "result.success" || IsFalse(frame, "ok") || Property(frame, "is_error").ValueKind == JsonValueKind.True
                        || Property(frame, "exitCode").ValueKind == JsonValueKind.Number && Number(frame, "exitCode") != 0)
                    {
                        success = false;
                        break;
                    }
                    if (Property(frame, "artifacts") is { ValueKind: JsonValueKind.Array } files) artifacts = files;
                }
                else if (type == "session.run.exit")
                {
                    exit = frame;
                    if (Property(frame, "artifacts") is { ValueKind: JsonValueKind.Array } files) artifacts = files;
                    success = Number(frame, "exitCode") == 0;
                    break;
                }
                else if (type == "session.run.artifacts") artifacts = Property(frame, "artifacts");
                else
                    foreach (var part in output.Project(type, frame)) yield return part;
            }
            if (success.HasValue || result.ValueKind == JsonValueKind.Object) break;
        }

        // result.success is a terminal result when the provider closes without an exit frame.
        // Prefer exitCode when both are available.
        success ??= result.ValueKind == JsonValueKind.Object ? true : null;
        if (success == true && !output.HasText && String(result, "result") is { Length: > 0 } answer)
            foreach (var part in wire.Text(Redact(answer, key))) yield return part;
        foreach (var part in output.CloseTools()) yield return part;
        var done = Receipt(session, cursor, success is null && cursor is not null, run: run);
        foreach (var part in wire.Tool(done.Item)) yield return part;
        var metadata = new { session_id = session, cursor, run_id = run, artifacts = Safe(artifacts, key), raw = Safe(result, key), exit = Safe(exit, key) };
        var usage = Usage(result, key);
        if (success == true) yield return wire.Finished(metadata, usage);
        else yield return wire.Failed(metadata, success == false ? "Cloude Codes reported a run failure."
            : "The Cloude Codes event stream ended before the run completed.", usage);
    }

    private static string EventsPath(string path, string cursor) => path + "/events?since=" + Uri.EscapeDataString(cursor);

    private static ResponseUsage? Usage(JsonElement frame, string key)
    {
        var usage = Property(frame, "usage");
        var cost = Property(frame, "total_cost_usd");
        if (usage.ValueKind != JsonValueKind.Object && cost.ValueKind != JsonValueKind.Number) return null;
        int? Count(string name) => Number(usage, name) is <= int.MaxValue and { } value ? (int)value : null;
        var input = SumTokens(Count("input_tokens"), Count("cache_read_input_tokens"), Count("cache_creation_input_tokens"));
        var output = Count("output_tokens");
        return new() { InputTokens = input, OutputTokens = output, TotalTokens = SumTokens(input, output),
            InputTokensDetails = new() { CachedTokens = Count("cache_read_input_tokens"), CacheWriteTokens = Count("cache_creation_input_tokens") },
            Raw = Safe(usage, key), AdditionalProperties = cost.ValueKind == JsonValueKind.Number ? new() { ["total_cost_usd"] = cost } : null };
    }

    private sealed class TurnOutput(AgentResponses wire, string key)
    {
        private readonly Dictionary<string, (int Index, string Item, string Name, JsonElement Input, JsonElement Raw)> tools = new(StringComparer.Ordinal);
        private readonly HashSet<string> messages = new(StringComparer.Ordinal);
        private readonly HashSet<string> finishedTools = new(StringComparer.Ordinal);
        internal bool HasText { get; private set; }

        internal IEnumerable<ResponseStreamPart> Project(string? type, JsonElement frame)
        {
            var message = Property(frame, "message");
            if (message.ValueKind != JsonValueKind.Object) message = frame;
            if (type is "assistant" or "user")
            {
                if (String(message, "id") is { } id && !messages.Add(id)) yield break;
                var content = Property(message, "content");
                if (type == "assistant" && (String(message, "text") ?? String(message, "content")) is { Length: > 0 } text)
                    foreach (var part in Text(text)) yield return part;
                foreach (var block in Array(content))
                {
                    if (type == "assistant" && String(block, "type") == "text" && String(block, "text") is { Length: > 0 } answer)
                        foreach (var part in Text(answer)) yield return part;
                    else if (type == "assistant" && String(block, "type") == "tool_use")
                        foreach (var part in StartTool(block)) yield return part;
                    else if (String(block, "type") == "tool_result")
                        foreach (var part in EndTool(block)) yield return part;
                }
            }
            else if (type == "tool_use")
                foreach (var part in StartTool(frame)) yield return part;
            else if (type == "tool_result")
                foreach (var part in EndTool(frame)) yield return part;
        }

        private IEnumerable<ResponseStreamPart> Text(string text)
        {
            HasText = true;
            return wire.Text(Redact(text, key));
        }

        private IEnumerable<ResponseStreamPart> StartTool(JsonElement block)
        {
            if (String(block, "id") is not { } native || String(block, "name") is not { Length: > 0 } tool || finishedTools.Contains(native)) yield break;
            var item = "cloudecodes-tool-" + Guid.NewGuid().ToString("N");
            var name = Redact(tool, key);
            var input = Safe(Property(block, "input"), key);
            if (tools.TryAdd(native, (wire.NextIndex, item, name, input, Safe(block, key))))
                yield return wire.StartTool(new() { Id = item, Name = name, ServerLabel = Id, Arguments = input.GetRawText(), Status = "in_progress" });
        }

        private IEnumerable<ResponseStreamPart> EndTool(JsonElement block)
        {
            if (String(block, "tool_use_id") is not { } native || !finishedTools.Add(native)) yield break;
            var failed = Property(block, "is_error").ValueKind == JsonValueKind.True;
            if (tools.Remove(native, out var call))
                yield return wire.EndTool(call.Index, AgentWireMetadata.Activity(Id, call.Item, call.Name,
                    Element(new { call = call.Raw, result = Safe(block, key) }), call.Input, failed));
            else
                foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, "cloudecodes-tool-" + Guid.NewGuid().ToString("N"),
                    Redact(String(block, "name") ?? "tool_result", key), Safe(block, key), failed: failed))) yield return part;
        }

        internal IEnumerable<ResponseStreamPart> CloseTools()
        {
            // Some streams only report tool invocation; no result is inferred.
            foreach (var (_, call) in tools)
                yield return wire.EndTool(call.Index, new() { Id = call.Item, ServerLabel = Id, Name = call.Name,
                    Arguments = call.Input.GetRawText(), Status = "incomplete", Output = call.Raw });
        }
    }
}
