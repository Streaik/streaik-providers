using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Cursor;

public static class CursorProviderRegistration
{
    public static IServiceCollection AddCursor(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CursorProvider.Id, "https://api.cursor.com/");
        PublicMediaDelivery.AddClient(services, CursorProvider.Assets);
        services.AddSingleton<CursorRepositoryLimit>();
        return services.AddProvider<CursorProvider>(CursorProvider.Id);
    }
}

internal sealed partial class CursorProvider(IHttpClientFactory clients, IProviderCredentials credentials, CursorRepositoryLimit repositoryLimit)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "cursor";
    internal const string Assets = "cursor-assets";
    internal const string ReceiptName = "cursor_agent_run";
    internal const string ReceiptPrefix = "cursor-receipt-";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var api = new CursorHttp(client, key, new Dictionary<string, string>());
        yield return Language("default", "Cursor Cloud Agent");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in Rows(await api.Get("v1/models", ct), "models"))
            if ((String(model, "id") ?? (model.ValueKind == JsonValueKind.String ? model.GetString() : null)) is { Length: > 0 } id && ids.Add(id))
                yield return Language("models/" + id, String(model, "displayName") ?? id, String(model, "description"));
        ids.Clear();
        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 0; page < 100; page++)
        {
            var raw = await api.Get("v1/agents?includeArchived=false" + (cursor is null ? "" : "&cursor=" + Escape(cursor)), ct);
            foreach (var agent in Rows(raw, "agents"))
                if (String(agent, "id") is { } id && ValidId(id) && ids.Add(id) && Property(agent, "archived").ValueKind != JsonValueKind.True)
                    yield return Language("agents/" + id, String(agent, "name") ?? id, String(agent, "description"));
            cursor = String(raw, "nextCursor");
            if (string.IsNullOrWhiteSpace(cursor)) yield break;
            if (!cursors.Add(cursor)) throw new JsonException("Cursor agent pagination did not advance.");
        }
        throw new JsonException("Cursor agent listing exceeded the page limit.");
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in ExecuteAsync(request, headers, false, ct))
            switch (part)
            {
                case ResponseCompleted completed: return completed.Response;
                case ResponseFailed failed: return failed.Response;
                case ResponseIncompleteEvent incomplete: return incomplete.Response;
            }
        throw new EndOfStreamException("Cursor returned no terminal response.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ExecuteAsync(request, headers, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> ExecuteAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, bool stream,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Tools?.Count > 0) throw new ProviderRequestException("Cursor uses its configured tools and remote MCP servers, not client tools.", 422);
        var model = request.Model ?? "default";
        var options = AgentResponses.Options(request, Id);
        using var client = clients.CreateClient(Id);
        var api = new CursorHttp(client, RequiredKey(credentials, Id), headers);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var output = new AgentResponses(model, Id);
        var events = model.StartsWith("operations/", StringComparison.Ordinal)
            ? ExecuteOperationAsync(model[11..], options, api, output, stream, deadline.Token)
            : RunAsync(request, model, options, api, output, stream, deadline.Token);
        yield return output.Created();
        await foreach (var part in events) yield return part;
    }

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, string model, Dictionary<string, JsonElement> options,
        CursorHttp api, AgentResponses output, bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var routeAgent = model.StartsWith("agents/", StringComparison.Ordinal) ? RequiredSegment(model[7..]) : null;
        var routeModel = model.StartsWith("models/", StringComparison.Ordinal) && model.Length > 7 ? model[7..] : null;
        if (routeAgent is null && routeModel is null && model is not ("default" or "cursor"))
            throw new ProviderRequestException("Cursor model must be default, models/{id} or agents/{id}.");
        var explicitAgent = Option(options, "agentId");
        var lastId = Option(options, "lastEventId");
        var maxReconnects = Bounded(options, "maxReconnects", 4, 0, 10);
        var maxPolls = Bounded(options, "maxPolls", 30, 1, 120);
        var body = options.Remove("body", out var native) ? Fields(native, "body") : options;
        var routedAgent = Agree(Agree(routeAgent, explicitAgent, "agentId"), Option(body, "agentId"), "agentId");
        var replayedAgent = routedAgent is null ? ReceiptAgent(request, model) : null;
        var agent = routedAgent ?? replayedAgent;
        var modelConfig = body.TryGetValue("model", out var configuredModel) ? Fields(configuredModel, "model") : [];
        var launch = Agree(replayedAgent is null ? routeModel : null, Option(modelConfig, "id"), "model.id");
        if (agent is not null && launch is not null) throw new ProviderRequestException("Cursor follow-up runs do not select a launch model.");
        NativeMediaOptions.Set(body, "prompt", Prompt(request, body.GetValueOrDefault("prompt")));
        if (launch is not null) NativeMediaOptions.Set(modelConfig, "id", launch);
        if (agent is null && modelConfig.Count != 0) NativeMediaOptions.Set(body, "model", modelConfig);
        if (agent is not null) body.Remove("model");
        var created = await api.Post(agent is null ? "v1/agents" : AgentPath(agent) + "/runs", body, ct);
        var startedRun = Property(created, "run");
        var returned = String(Property(created, "agent"), "id") ?? String(startedRun, "agentId");
        if (agent is not null && returned is not null && agent != returned) throw new JsonException("Cursor returned a run for a different agent.");
        agent ??= returned;
        if (agent is null || !ValidId(agent) || String(startedRun, "id") is not { } run || !ValidId(run))
            throw new JsonException("Cursor run creation omitted valid agent/run IDs.");
        var path = RunPath(agent, run);
        var receipt = Element(new { agentId = agent, runId = run, model });
        foreach (var part in output.Tool(Tool(ReceiptPrefix + run, ReceiptName, receipt, receipt))) yield return part;

        var frames = new List<Frame>();
        var remaining = 512 * 1024;
        var truncated = false;
        var capture = new RunCapture(lastId);
        JsonElement result = default;
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var textIndex = -1;
        var reasoningIndex = -1;
        var state = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal);
        await foreach (var frame in RunFramesAsync(api, path, capture, maxReconnects, maxPolls, ct))
        {
            var raw = api.Safe(frame.Data);
            var length = raw.GetRawText().Length + (frame.Event?.Length ?? 0) + (frame.Id?.Length ?? 0);
            if (frames.Count < 2048 && length <= remaining) { frames.Add(frame with { Data = raw }); remaining -= length; }
            else truncated = true;
            switch (frame.Event)
            {
                case "assistant" when String(raw, "text") is { Length: > 0 } delta:
                    if (stream && textIndex < 0)
                    {
                        textIndex = output.NextIndex;
                        foreach (var part in output.StartText()) yield return part;
                    }
                    text.Append(delta);
                    if (stream) yield return output.TextDelta(textIndex, delta);
                    break;
                case "thinking" when String(raw, "text") is { Length: > 0 } delta:
                    if (reasoningIndex < 0)
                    {
                        reasoningIndex = output.NextIndex;
                        yield return output.StartReasoning();
                    }
                    reasoning.Append(delta);
                    yield return output.ReasoningDelta(reasoningIndex, delta);
                    break;
                case "tool_call":
                    if (String(raw, "callId") is not { Length: > 0 } call) throw new JsonException("Cursor tool event omitted callId.");
                    if (!state.TryGetValue(call, out var fields)) state[call] = fields = new(StringComparer.Ordinal);
                    foreach (var property in raw.EnumerateObject()) fields[property.Name] = property.Value;
                    break;
                case "result": result = raw; break;
            }
        }
        var finalStatus = String(result, "status");
        var finalText = ResultText(result);
        if (textIndex >= 0)
        {
            var received = text.ToString();
            // A poll after an expired cursor can recover the final suffix without re-emitting the prefix.
            if (finalText is not null && finalText.StartsWith(received, StringComparison.Ordinal) && finalText.Length > received.Length)
            {
                yield return output.TextDelta(textIndex, finalText[received.Length..]);
                received = finalText;
            }
            foreach (var part in output.EndText(textIndex, received)) yield return part;
        }
        else if ((finalText ?? text.ToString()) is { Length: > 0 } completeText)
            foreach (var part in output.Text(completeText)) yield return part;
        if (reasoningIndex >= 0) foreach (var part in output.EndReasoning(reasoningIndex, reasoning.ToString())) yield return part;
        foreach (var (call, fields) in state)
        {
            var tool = Element(fields);
            var args = Property(tool, "args");
            var toolResult = Property(tool, "result");
            foreach (var part in output.Tool(Tool(call, String(tool, "name") ?? "cursor_tool",
                args.ValueKind == JsonValueKind.Undefined ? Element(new { }) : args, toolResult.ValueKind == JsonValueKind.Undefined ? tool : toolResult,
                String(tool, "status") is "failed" or "error" ? "failed" : "completed"))) yield return part;
        }

        var agentPath = AgentPath(agent);
        var usage = api.Safe(await api.Get(agentPath + "/usage?runId=" + Escape(run), ct));
        var artifacts = await api.Get(agentPath + "/artifacts", ct);
        var artifactAssets = new List<string>();
        var assetBudget = 32 * 1024 * 1024;
        foreach (var artifact in Rows(artifacts, "artifacts").Take(64))
        {
            if (String(artifact, "path") is not { Length: > 0 and <= 2048 } filename) continue;
            var download = await api.Get(agentPath + "/artifacts/download?path=" + Escape(filename), ct);
            if (String(download, "url") is not { } url) continue;
            artifactAssets.Add(url);
            var safe = api.Safe(download, url);
            var resultMetadata = new { path = filename, artifact = api.Safe(artifact, url), download = safe };
            var (data, mime) = await DownloadArtifactAsync(url, assetBudget, ct);
            System.Buffers.Text.Base64.IsValid(data, out var length);
            assetBudget -= length;
            var file = Element(new { content = new[] { new { type = "resource", resource = new { uri = "cursor:artifact/" + Escape(filename), mimeType = mime, blob = data } } }, structuredContent = resultMetadata });
            foreach (var part in output.Tool(Tool($"cursor-artifact-{run}-{output.NextIndex}", "cursor_artifact", Element(new { path = filename }), file))) yield return part;
        }
        var metadata = new { agentId = agent, runId = run, lastEventId = capture.LastId, retentionSeconds = capture.Retention, created = api.Safe(created),
            result = result.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : result, usage, artifacts = api.Safe(artifacts, [.. artifactAssets]),
            events = frames, eventsTruncated = truncated };
        var totals = Property(usage, "totalUsage");
        var tokens = new ResponseUsage { InputTokens = Int(totals, "inputTokens") ?? 0, OutputTokens = Int(totals, "outputTokens") ?? 0,
            TotalTokens = Int(totals, "totalTokens") ?? 0 };
        if (finalStatus is "ERROR" or "CANCELLED" or "EXPIRED") yield return output.Failed(metadata, "Cursor run ended with status " + finalStatus + ".", tokens);
        else if (!capture.Complete) yield return output.Incomplete(output.Result("incomplete", metadata, tokens));
        else yield return output.Finished(metadata, tokens);
    }

    private async Task<(string Data, string Mime)> DownloadArtifactAsync(string url, int limit, CancellationToken ct)
    {
        using var client = clients.CreateClient(Assets);
        using var request = new HttpRequestMessage(HttpMethod.Get, PublicMediaDelivery.RequirePublicHttpsUri(url));
        using var response = await NativeHttp.SendAsync(client, request, ct);
        if (response.Content.Headers.ContentLength > limit) throw new ProviderRequestException("Cursor artifacts exceed the inline size limit.", 413);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return (await BoundedBase64Async(stream, limit, ct), response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream");
    }

    private static async IAsyncEnumerable<Frame> RunFramesAsync(CursorHttp api, string path, RunCapture capture, int maxReconnects, int maxPolls,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<(string?, string)>();
        var terminal = false;
        for (var attempt = 0; attempt <= maxReconnects; attempt++)
        {
            var expired = false;
            await using var source = api.Stream(path + "/stream", capture.LastId, ct).GetAsyncEnumerator(ct);
            while (true)
            {
                Frame frame;
                try { if (!await source.MoveNextAsync()) break; frame = source.Current; }
                catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Gone or HttpStatusCode.Conflict) { expired = true; break; }
                catch (HttpRequestException e) when (e.StatusCode is null || (int)e.StatusCode >= 500) { break; }
                catch (IOException) { break; }
                capture.Retention = frame.RetentionSeconds ?? capture.Retention;
                // A reset must be handled before deduplication; never replay from the beginning on cursor expiry.
                if (frame.Event == "error" && String(frame.Data, "code") == "cursor_expired") { yield return frame; expired = true; break; }
                if (frame.Id is { } id && !seen.Add((frame.Event, id))) continue;
                capture.LastId = frame.Id ?? capture.LastId;
                terminal |= frame.Event == "result" && Terminal(String(frame.Data, "status"));
                yield return frame;
                if (frame.Event == "done" && terminal) { capture.Complete = true; yield break; }
                if (frame.Event is "done" or "error") { expired = true; break; }
            }
            if (expired || terminal) break;
            if (attempt < maxReconnects) await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), ct);
        }
        if (terminal) { capture.Complete = true; yield break; }
        for (var poll = 0; poll < maxPolls; poll++)
        {
            var raw = await api.Get(path, ct);
            var run = Property(raw, "run") is { ValueKind: JsonValueKind.Object } nested ? nested : raw;
            if (Terminal(String(run, "status")))
            {
                yield return new("result", null, run, capture.Retention);
                capture.Complete = true;
                yield break;
            }
            yield return new("status", null, run, capture.Retention);
            if (poll + 1 < maxPolls) await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(poll, 5)))), ct);
        }
    }

    private sealed class RunCapture(string? lastId)
    {
        internal string? LastId { get; set; } = lastId;
        internal string? Retention { get; set; }
        internal bool Complete { get; set; }
    }

    private static bool Terminal(string? status) => status is "FINISHED" or "ERROR" or "CANCELLED" or "EXPIRED";
    private static string? ResultText(JsonElement raw) => String(raw, "text") ?? String(raw, "result") ?? String(Property(raw, "result"), "text");
    private static Model Language(string id, string name, string? description = null) => new() { Id = id, Name = name, Description = description, OwnedBy = Id, Type = "language", Tags = ["agent"] };
    private static string? Agree(string? left, string? right, string field) => left is not null && right is not null && left != right
        ? throw new ProviderRequestException($"Conflicting Cursor {field}.") : left ?? right;
    private static string? Option(Dictionary<string, JsonElement> values, string field) => !values.Remove(field, out var value) || value.ValueKind == JsonValueKind.Null
        ? null : value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()
        : throw new ProviderRequestException($"Cursor {field} must be a nonempty string.");
    private static int Bounded(Dictionary<string, JsonElement> values, string field, int fallback, int min, int max)
        => !values.Remove(field, out var value) ? fallback : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= min && n <= max
            ? n : throw new ProviderRequestException($"Cursor {field} must be between {min} and {max}.");
    private static int? Int(JsonElement raw, string key) => Property(raw, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) ? n : null;
    private static Dictionary<string, JsonElement> Fields(JsonElement raw, string name) => raw.ValueKind == JsonValueKind.Object
        ? raw.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal)
        : throw new ProviderRequestException($"Cursor {name} must be an object.");
    private static IEnumerable<JsonElement> Rows(JsonElement raw, string name) => MediaHttp.Array(raw.ValueKind == JsonValueKind.Array ? raw
        : Property(raw, "items") is { ValueKind: JsonValueKind.Array } items ? items : Property(raw, name));
    private static string AgentPath(string id) => "v1/agents/" + RequiredSegment(id);
    private static string RunPath(string agent, string run) => AgentPath(agent) + "/runs/" + RequiredSegment(run);
    private static string RequiredSegment(string id) => ValidId(id) ? Escape(id) : throw new ProviderRequestException("Invalid Cursor resource ID.");
    private static bool ValidId(string id) => id is { Length: > 0 and <= 256 } && id is not ("." or "..") && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static ResponseMcpCallItem Tool(string id, string name, JsonElement arguments, JsonElement result, string status = "completed")
        => new() { Id = id, Name = name, ServerLabel = Id, Status = status, Arguments = arguments.GetRawText(), Output = result };
}
