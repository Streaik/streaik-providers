using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SundayPyjamasRegistration
{
    public static IServiceCollection AddSundayPyjamas(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SundayPyjamasProvider.Id, "https://suite.sundaypyjamas.com/api/v1/");
        return services.AddProvider<SundayPyjamasProvider>(SundayPyjamasProvider.Id);
    }
}

internal sealed class SundayPyjamasProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "sundaypyjamas";
    private const string ChatModel = "llama-3.3-70b-versatile";
    private const string AgentsPath = "managed-agents/agents";
    internal const string SessionTool = "sundaypyjamas_session";
    internal const string ReceiptPrefix = "sundaypyjamas-session-";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "agentId", "host", "content-length" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.GetAsync<JsonElement>(client, AgentsPath, NativeHttp.Bearer(key), ct);
        yield return new() { Id = ChatModel, Name = ChatModel, Type = "language", OwnedBy = "SundayPyjamas" };
        foreach (var agent in Rows(raw, "agents"))
        {
            if (String(agent, "id") is not { } id || !ValidSegment(id) || id == ChatModel) continue;
            yield return new() { Id = id, Name = String(agent, "name") ?? id, Type = "language", OwnedBy = "SundayPyjamas",
                Description = String(agent, "description") ?? String(agent, "businessUseCase"), Tags = ["agent"] };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response!;
            if (part is ResponseFailed failed) return failed.Response!;
        }
        throw new IOException("SundayPyjamas did not finish the turn.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model is not { } model || !ValidSegment(model))
            throw new ProviderRequestException("SundayPyjamas requires a model or managed agent ID.");
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } value ? value.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("SundayPyjamas does not accept client-configured tools on this route.", 422);

        var options = AgentWireMetadata.ScopedOptions(request, Id, Reserved);
        var key = RequiredKey(credentials, Id);
        var wire = new AgentResponses(model, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var run = model == ChatModel ? ChatAsync(client, wire, request, options, key, headers, deadline.Token)
            : AgentAsync(client, wire, request, model, options, key, headers, deadline.Token);
        await foreach (var part in run) yield return part;
    }

    private static async IAsyncEnumerable<ResponseStreamPart> ChatAsync(HttpClient client, AgentResponses wire, ResponseRequest request,
        Dictionary<string, JsonElement> options, string key, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!options.ContainsKey("messages"))
        {
            var messages = (request.Input?.Items ?? []).OfType<ResponseInputMessage>()
                .Select(item => new { role = item.Role == ResponseRole.Developer ? "system" : item.Role.ToString().ToLowerInvariant(), content = Text(item) })
                .Where(item => item.role is "user" or "assistant" or "system" && !string.IsNullOrWhiteSpace(item.content)).ToList();
            if (messages.Count == 0 && request.Input?.Text is { } text && !string.IsNullOrWhiteSpace(text))
                messages.Add(new { role = "user", content = text });
            if (messages.Count == 0) throw new ProviderRequestException("SundayPyjamas chat requires non-empty messages.");
            if (!string.IsNullOrWhiteSpace(request.Instructions)) messages.Insert(0, new { role = "system", content = request.Instructions });
            NativeMediaOptions.Set(options, "messages", messages);
        }
        NativeMediaOptions.Set(options, "model", ChatModel);
        using var message = NativeHttp.Post("chat", options, NativeHttp.Bearer(key), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        yield return wire.Created();
        var output = new StringBuilder();
        var buffer = new char[2048];
        var index = wire.NextIndex;
        // Unlike agent messages, this endpoint serves raw text even when labeled text/event-stream.
        while (await reader.ReadAsync(buffer.AsMemory(), ct) is > 0 and var length)
        {
            if (output.Length == 0) foreach (var part in wire.StartText()) yield return part;
            var delta = new string(buffer, 0, length);
            output.Append(delta);
            yield return wire.TextDelta(index, delta);
        }
        var textOutput = output.ToString();
        if (output.Length > 0) foreach (var part in wire.EndText(index, textOutput)) yield return part;
        yield return wire.Finished(new { response = textOutput });
    }

    private static async IAsyncEnumerable<ResponseStreamPart> AgentAsync(HttpClient client, AgentResponses wire, ResponseRequest request,
        string model, Dictionary<string, JsonElement> options, string key, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var mode = TakeString(options, "mode") ?? "assist";
        if (mode is not ("assist" or "autonomous")) throw new ProviderRequestException("SundayPyjamas mode must be assist or autonomous.");
        var sessionId = TakeString(options, "sessionId");
        if (sessionId is null)
        {
            var receipt = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "sessionId");
            if (receipt.ValueKind != JsonValueKind.Undefined)
            {
                if (!string.Equals(String(receipt, "agentId"), model, StringComparison.Ordinal))
                    throw new ProviderRequestException("SundayPyjamas session belongs to a different agent.");
                sessionId = String(receipt, "sessionId");
            }
        }
        if (sessionId is not null && !ValidSegment(sessionId)) throw new ProviderRequestException("Invalid SundayPyjamas session ID.");
        var hasSessionOptions = options.Remove("session", out var sessionOptions);
        if (hasSessionOptions && sessionOptions.ValueKind != JsonValueKind.Object)
            throw new ProviderRequestException("SundayPyjamas session options must be an object.");
        var sessionBody = hasSessionOptions ? NativeMediaOptions.ReadScoped(Id, new Dictionary<string, JsonElement> { [Id] = sessionOptions }, Reserved) : [];
        if (sessionBody.Count != 0 && (sessionId is not null || mode == "autonomous"))
            throw new ProviderRequestException("SundayPyjamas session options require a new assist session.");

        var field = mode == "autonomous" ? "task" : "message";
        if (!options.ContainsKey(field))
        {
            var text = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().Reverse().Where(item => item.Role == ResponseRole.User)
                .Select(Text).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? request.Input?.Text;
            if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException($"SundayPyjamas requires a user message or native {field}.");
            NativeMediaOptions.Set(options, field, text);
        }

        var auth = NativeHttp.Bearer(key);
        var agentPath = $"{AgentsPath}/{Uri.EscapeDataString(model)}";
        var metadata = new Dictionary<string, object?> { ["agentId"] = model };
        yield return wire.Created();
        if (mode == "autonomous")
        {
            if (sessionId is not null) NativeMediaOptions.Set(options, "sessionId", sessionId);
            var runs = $"{agentPath}/runs";
            var started = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, runs, options, auth, headers, Json, ct);
            sessionId = ReadId(started, "sessionId");
            var runId = ReadId(started, "runId");
            metadata["sessionId"] = sessionId;
            metadata["runId"] = runId;
            metadata["created"] = Safe(started, key);
            yield return wire.InProgress(new { agentId = model, sessionId, runId, created = metadata["created"] });
            var path = $"{runs}/{Uri.EscapeDataString(runId)}";
            while (true)
            {
                var run = await NativeHttp.GetAsync<JsonElement>(client, path, auth, ct);
                var safeRun = Safe(run, key);
                metadata["run"] = safeRun;
                yield return wire.InProgress(new { agentId = model, sessionId, runId, run = safeRun });
                var status = String(Property(run, "run"), "status");
                if (status == "completed") break;
                if (status == "failed")
                {
                    yield return wire.Failed(metadata, "SundayPyjamas run failed.");
                    yield break;
                }
                if (status is not ("pending" or "running")) throw new JsonException("SundayPyjamas returned an unknown run status.");
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        else
        {
            var isNew = sessionId is null;
            if (isNew)
            {
                var created = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, $"{agentPath}/sessions",
                    sessionBody, auth, headers, Json, ct);
                sessionId = ReadId(Property(created, "session"), "id");
                metadata["session"] = Safe(created, key);
            }

            metadata["sessionId"] = sessionId;
            var path = $"managed-agents/sessions/{Uri.EscapeDataString(sessionId!)}";
            var timelinePath = $"{path}/events";
            var baseline = isNew ? new HashSet<string>(StringComparer.Ordinal)
                : Rows(await NativeHttp.GetAsync<JsonElement>(client, timelinePath, auth, ct), "events")
                    .Select(EventId).ToHashSet(StringComparer.Ordinal);
            var events = new List<object>();
            metadata["events"] = events;
            using (var message = NativeHttp.Post($"{path}/messages", options, auth, headers, Json, "text/event-stream"))
            using (var response = await NativeHttp.SendAsync(client, message, ct))
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct))
                {
                    var raw = new { @event = frame.EventType, id = frame.EventId, data = FrameData(frame.Data, key) };
                    events.Add(raw);
                    yield return wire.InProgress(new { agentId = model, sessionId, events = new[] { raw } });
                    if (frame.EventType != "error") continue;
                    yield return wire.Failed(metadata, "SundayPyjamas message stream failed.");
                    yield break;
                }
            }
            var timeline = await NativeHttp.GetAsync<JsonElement>(client, timelinePath, auth, ct);
            metadata["timeline"] = Safe(timeline, key);
            var reply = new StringBuilder();
            foreach (var item in Rows(timeline, "events"))
            {
                if (baseline.Contains(EventId(item))) continue;
                if (String(item, "type") == "turn_run" && String(item, "status") == "failed")
                {
                    yield return wire.Failed(metadata, "SundayPyjamas assist turn failed.");
                    yield break;
                }
                if (String(item, "type") == "message" && String(item, "role") == "assistant") reply.Append(String(item, "content"));
            }
            if (reply.Length > 0) foreach (var part in wire.Text(reply.ToString())) yield return part;
        }

        var output = JsonSerializer.SerializeToElement(metadata, Json);
        foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, ReceiptPrefix + Guid.NewGuid().ToString("N"), SessionTool,
            output, new { agentId = model, sessionId }))) yield return part;
        yield return wire.Finished(output);
    }

    private static string Text(ResponseInputMessage item) => item.Content.Text ?? string.Join('\n', (item.Content.Parts ?? []).Select(part => part switch
    {
        InputTextPart input => input.Text,
        OutputTextPart output => output.Text,
        _ => throw new ProviderRequestException("SundayPyjamas accepts text messages only.", 422)
    }));

    private static JsonElement.ArrayEnumerator Rows(JsonElement root, string name) => Property(root, name) is { ValueKind: JsonValueKind.Array } array
        ? array.EnumerateArray() : throw new JsonException($"SundayPyjamas response is missing the '{name}' array.");

    private static bool ValidSegment(string? value) => !string.IsNullOrWhiteSpace(value) && value is not ("." or "..")
        && !value.Contains('/') && !value.Contains('\\');

    private static string ReadId(JsonElement raw, string name) => String(raw, name) is { } id && ValidSegment(id) ? id
        : throw new JsonException($"SundayPyjamas response is missing a valid '{name}'.");

    private static string EventId(JsonElement raw) => String(raw, "id") is { } id && !string.IsNullOrWhiteSpace(id) ? id
        : throw new JsonException("SundayPyjamas event is missing its ID.");

    private static string? TakeString(Dictionary<string, JsonElement> options, string name)
    {
        if (!options.Remove(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)) return text;
        throw new ProviderRequestException($"SundayPyjamas {name} must be a non-empty string.");
    }

    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);

    private static JsonElement FrameData(string data, string key)
    {
        try { return Safe(JsonSerializer.Deserialize<JsonElement>(data, Json), key); }
        catch (JsonException) { return Safe(JsonSerializer.SerializeToElement(data, Json), key); }
    }
}
