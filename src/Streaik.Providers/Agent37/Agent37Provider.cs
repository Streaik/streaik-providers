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

namespace Streaik.Providers;

public static class Agent37ProviderRegistration
{
    public static IServiceCollection AddAgent37(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, Agent37Provider.Id, "https://api.agent37.com/");
        return services.AddProvider<Agent37Provider>(Agent37Provider.Id);
    }
}

internal sealed class Agent37Provider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "agent37";
    internal const string ReceiptPrefix = "agent37-session-";
    internal const string SessionTool = "create_agent37_session";
    private const int MaxAttachmentBytes = 25 * 1024 * 1024;
    private static readonly HashSet<string> Harnesses = new(StringComparer.OrdinalIgnoreCase)
        { "hermes", "openclaw", "claude-code", "codex", "grok", "opencode" };
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "input", "files", "stream", "instance", "instance_id", "instanceId", "session_id", "sessionId", "agent", "model",
          "reasoningEffort", "reasoning_effort", "x-agent37-key" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var root = await NativeHttp.GetAsync<JsonElement>(client, "v1/instances", h => h.Authorization = new("Bearer", key), ct, Json);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Array(Property(root, "data")))
        {
            if (String(item, "id") is not { } instance || !ValidInstance(instance) || !seen.Add(instance)) continue;
            var name = String(item, "name") ?? instance;
            var created = ProviderModelJson.ReadCreated(item);
            yield return new() { Id = instance, Name = name, Type = "language", OwnedBy = "Agent37", Created = created, Tags = ["agent"] };
            var route = new Route(instance, null, null);
            foreach (var harness in Harnesses)
                foreach (var model in Array(Property(await TryCatalogAsync(client, route, harness, key, ct), "data")))
                {
                    if (String(model, "id") is not { } native || string.IsNullOrWhiteSpace(native)) continue;
                    var slug = $"{instance}/{harness}/{native}";
                    if (!seen.Add(slug)) continue;
                    yield return new() { Id = slug, Name = $"{name} {harness} {String(model, "label") ?? native}", Type = "language",
                        OwnedBy = String(model, "owned_by") ?? harness, Created = ProviderModelJson.ReadCreated(model) ?? created, Tags = ["agent"] };
                }
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (route, body, session) = await PrepareAsync(client, request, key, false, ct);
        using var response = await SendAsync(client, route, HttpMethod.Post, "/v1/responses", key, JsonContent.Create(body, options: Json), ct);
        var raw = Safe(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var returned = String(raw, "session_id") ?? session;
        var wire = new AgentResponses(request.Model!, Id, String(raw, "id"), ProviderModelJson.ReadCreated(raw));
        if (session is null && returned is not null) wire.Add(Receipt(route, returned));
        if (String(raw, "output_text") is { Length: > 0 } text) wire.Add(wire.Message(text));
        var metadata = new { session_id = returned, response_id = String(raw, "id"), raw };
        if (Failed(raw)) return wire.Failed(metadata, Error(raw), Usage(raw)).Response!;
        if (returned is null) throw new JsonException("Agent37 did not return a session ID.");
        return wire.Complete(metadata, Usage(raw));
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (route, body, session) = await PrepareAsync(client, request, key, true, ct);
        using var response = await SendAsync(client, route, HttpMethod.Post, "/v1/responses", key, JsonContent.Create(body, options: Json), ct, sse: true);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        AgentResponses? output = null;
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        int? textIndex = null, reasoningIndex = null;
        string? responseId = null;
        var receiptEmitted = session is not null;
        var openTools = new Dictionary<string, Queue<(int Index, ResponseMcpCallItem Item)>>(StringComparer.OrdinalIgnoreCase);
        var events = new List<object>();
        await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (frame.Data == "[DONE]") break;
            if (string.IsNullOrWhiteSpace(frame.Data)) continue;
            var raw = Safe(JsonSerializer.Deserialize<JsonElement>(frame.Data, Json), key);
            var type = String(raw, "type") ?? frame.EventType;
            var data = Property(raw, "response") is { ValueKind: JsonValueKind.Object } nested ? nested : raw;
            if (type is "response.created" or "response.completed" or "response.failed")
            {
                session = String(data, "session_id") ?? session;
                responseId = String(data, "id") ?? responseId;
            }
            events.Add(new { type, raw });
            if (output is null)
            {
                output = new AgentResponses(request.Model!, Id, responseId, ProviderModelJson.ReadCreated(data));
                yield return output.Created();
            }
            if (!receiptEmitted && session is not null)
            {
                foreach (var part in output.Tool(Receipt(route, session))) yield return part;
                receiptEmitted = true;
            }
            switch (type)
            {
                case "response.output_text.delta":
                    if ((String(raw, "text") ?? String(raw, "delta")) is not { Length: > 0 } delta) break;
                    if (textIndex is null)
                    {
                        textIndex = output.NextIndex;
                        foreach (var part in output.StartText()) yield return part;
                    }
                    text.Append(delta);
                    yield return output.TextDelta(textIndex.Value, delta);
                    break;
                case "response.reasoning.delta":
                    if ((String(raw, "text") ?? String(raw, "delta")) is not { Length: > 0 } thought) break;
                    if (reasoningIndex is null)
                    {
                        reasoningIndex = output.NextIndex;
                        yield return output.StartReasoning();
                    }
                    reasoning.Append(thought);
                    yield return output.ReasoningDelta(reasoningIndex.Value, thought);
                    break;
                case "response.tool_call.started":
                {
                    var tool = String(raw, "tool") ?? "agent37_tool";
                    if (!openTools.TryGetValue(tool, out var pending)) openTools[tool] = pending = new();
                    var item = AgentWireMetadata.Activity(Id, $"agent37-tool-{Guid.NewGuid():N}", tool, raw, raw);
                    pending.Enqueue((output.NextIndex, item));
                    yield return output.StartTool(new() { Id = item.Id, Name = item.Name, ServerLabel = Id, Arguments = item.Arguments, Status = "in_progress" });
                    break;
                }
                case "response.tool_call.completed" or "response.tool_call.failed":
                {
                    var tool = String(raw, "tool") ?? "agent37_tool";
                    var failed = type.EndsWith(".failed", StringComparison.Ordinal);
                    if (openTools.TryGetValue(tool, out var pending) && pending.TryDequeue(out var started))
                    {
                        var item = started.Item;
                        item.Status = failed ? "failed" : "completed";
                        item.Output = failed ? null : raw;
                        item.Error = failed ? raw : null;
                        yield return output.EndTool(started.Index, item);
                    }
                    else foreach (var part in output.Tool(AgentWireMetadata.Activity(Id, $"agent37-tool-{Guid.NewGuid():N}", tool, raw, failed: failed))) yield return part;
                    break;
                }
                case "response.completed" or "response.failed" or "error":
                {
                    if (reasoningIndex is { } ri)
                        foreach (var part in output.EndReasoning(ri, reasoning.ToString())) yield return part;
                    if (textIndex is { } ti)
                        foreach (var part in output.EndText(ti, text.ToString())) yield return part;
                    else if (String(data, "output_text") is { Length: > 0 } complete)
                        foreach (var part in output.Text(complete)) yield return part;
                    var metadata = new { session_id = session, response_id = responseId, raw, events };
                    yield return type != "response.completed" || Failed(data) ? output.Failed(metadata, Error(data), Usage(data))
                        : output.Finished(metadata, Usage(data));
                    yield break;
                }
            }
        }
        if (output is null) throw new IOException("Agent37 returned no events.");
        yield return output.Failed(new { session_id = session, response_id = responseId, events }, "The Agent37 stream ended before completion.");
    }

    private async Task<(Route Route, Dictionary<string, JsonElement> Body, string? Session)> PrepareAsync(HttpClient client, ResponseRequest request,
        string key, bool stream, CancellationToken ct)
    {
        var route = ParseRoute(request.Model);
        if (request.Tools?.Any() == true || request.Text is { } format && String(Property(JsonSerializer.SerializeToElement(format, Json), "format"), "type") is not (null or "text"))
            throw new ProviderRequestException("Agent37 runs its own tools and returns text.", 422);
        var latest = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(message => message.Role == ResponseRole.User);
        var attachments = new List<EmbeddedAttachment>();
        var texts = new List<string>();
        if (latest?.Content.Text is { } text) texts.Add(text);
        foreach (var part in latest?.Content.Parts ?? [])
            switch (part)
            {
                case InputTextPart plain: texts.Add(plain.Text); break;
                case InputFilePart { FileId: null, FileUrl: null, FileData: { } data } file: Add(data, file.Filename); break;
                case InputImagePart { FileId: null, ImageUrl: { } data }: Add(data, null); break;
                default: throw new ProviderRequestException("Agent37 attachments must be inline base64.", 422);
            }
        var input = string.Join('\n', texts.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (string.IsNullOrWhiteSpace(input)) input = request.Input?.Text ?? request.Instructions;
        if (string.IsNullOrWhiteSpace(input)) throw new ProviderRequestException("Agent37 requires a nonempty user message.");

        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var session = Option("session_id", "sessionId") ?? AgentWireMetadata.Continuation(request, Id, SessionTool, ReceiptPrefix, "session_id");
        var agent = route.Harness ?? Option("agent");
        if (agent is not null && !Harnesses.Contains(agent)) throw new ProviderRequestException("Unknown Agent37 harness.");
        var model = route.Model ?? Option("model");
        var body = options.Where(pair => !Reserved.Contains(pair.Key)).ToDictionary();
        NativeMediaOptions.Set(body, "input", input);
        NativeMediaOptions.Set(body, "stream", stream);
        if (session is not null) NativeMediaOptions.Set(body, "session_id", session);
        if (agent is not null) NativeMediaOptions.Set(body, "agent", agent);
        if (model is not null) NativeMediaOptions.Set(body, "model", model);
        if (options.TryGetValue("reasoning_effort", out var effort) || options.TryGetValue("reasoningEffort", out effort))
            NativeMediaOptions.Set(body, "reasoning_effort", effort);
        else if (request.Reasoning?.Effort is { } reasoningEffort) NativeMediaOptions.Set(body, "reasoning_effort", reasoningEffort);
        if (attachments.Count != 0)
        {
            var paths = new List<string>();
            foreach (var attachment in attachments)
            {
                var path = $"/home/user/.agent37-gateway/workspace/streaik/{Guid.NewGuid():N}-{attachment.Filename}";
                using var content = new ByteArrayContent(attachment.Bytes) { Headers = { ContentType = new(attachment.MediaType) } };
                using var upload = await SendAsync(client, route, HttpMethod.Put, $"/v1/files/content?path={Uri.EscapeDataString(path)}&overwrite=false", key, content, ct);
                var raw = await NativeHttp.ReadAsync<JsonElement>(upload, Json, ct);
                paths.Add(String(raw, "path") ?? path);
            }
            NativeMediaOptions.Set(body, "files", paths);
        }
        return (route, body, session);

        string? Option(params string[] names) => names.Select(name => options.GetValueOrDefault(name))
            .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

        void Add(string data, string? filename)
        {
            if (data.Length > 4L * MaxAttachmentBytes / 3 + 128) throw new ProviderRequestException("Agent37 attachment is too large.", 413);
            var file = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                ? EmbeddedAttachment.FromDataUrl(data, filename) : EmbeddedAttachment.FromBase64(data, null, filename);
            if (attachments.Sum(item => (long)item.Bytes.Length) + file.Bytes.Length > MaxAttachmentBytes)
                throw new ProviderRequestException("Agent37 attachments are too large.", 413);
            attachments.Add(file);
        }
    }

    private static async Task<JsonElement> TryCatalogAsync(HttpClient client, Route route, string harness, string key, CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(client, route, HttpMethod.Get, $"/v1/models?agent={Uri.EscapeDataString(harness)}", key, null, ct);
            return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        }
        catch (HttpRequestException error) when (error.StatusCode is not null) { return default; }
        catch (JsonException) { return default; }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Route route, HttpMethod method, string path, string key,
        HttpContent? body, CancellationToken ct, bool sse = false)
    {
        using var request = new HttpRequestMessage(method, $"https://{route.Instance}.agent37.app{path}") { Content = body };
        request.Headers.Add("X-Agent37-Key", key);
        request.Headers.Accept.ParseAdd(sse ? "text/event-stream" : "application/json");
        return await NativeHttp.SendAsync(client, request, ct);
    }

    private static Route ParseRoute(string? model)
    {
        var parts = (model ?? "").Split('/', 3);
        if (!ValidInstance(parts[0]) || parts.Length == 2 || parts.Length == 3 && (!Harnesses.Contains(parts[1]) || string.IsNullOrWhiteSpace(parts[2])))
            throw new ProviderRequestException("Use an Agent37 model of the form instance or instance/harness/model.");
        return new(parts[0], parts.Length == 3 ? parts[1] : null, parts.Length == 3 ? parts[2] : null);
    }

    private static bool ValidInstance(string instance) => instance.Length is > 0 and <= 63
        && char.IsAsciiLetterOrDigit(instance[0]) && char.IsAsciiLetterOrDigit(instance[^1])
        && instance.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');

    private static ResponseMcpCallItem Receipt(Route route, string session) => AgentWireMetadata.Activity(Id, ReceiptPrefix + Guid.NewGuid().ToString("N"),
        SessionTool, JsonSerializer.SerializeToElement(new { session_id = session, instance_id = route.Instance }, Json));

    private static JsonElement Safe(JsonElement raw, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(raw), key);
    private static bool Failed(JsonElement raw) => String(raw, "status") is "failed" or "error" || Property(raw, "error").ValueKind is JsonValueKind.Object or JsonValueKind.String;
    private static string Error(JsonElement raw) => String(Property(raw, "error"), "message") ?? String(raw, "error") ?? String(raw, "message") ?? "Agent37 did not complete the turn.";
    private static ResponseUsage? Usage(JsonElement data)
    {
        if (Property(data, "usage") is not { ValueKind: JsonValueKind.Object } raw) return null;
        var usage = raw.Deserialize<ResponseUsage>(ResponseJson.Default);
        if (usage is { TotalTokens: null, InputTokens: { } input, OutputTokens: { } output } && (long)input + output <= int.MaxValue)
            usage.TotalTokens = input + output;
        return usage;
    }

    private sealed record Route(string Instance, string? Harness, string? Model);
}
