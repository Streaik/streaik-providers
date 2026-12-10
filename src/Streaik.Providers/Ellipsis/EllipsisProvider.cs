using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class EllipsisRegistration
{
    public static IServiceCollection AddEllipsis(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EllipsisProvider.Id, "https://api.ellipsis.dev/");
        return services.AddProvider<EllipsisProvider>(EllipsisProvider.Id);
    }
}

internal sealed partial class EllipsisProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "ellipsis";
    private const string SessionTool = "create_ellipsis_session";
    private const string ReceiptPrefix = "ellipsis-create-session-";
    private static readonly HashSet<string> OptionsReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "agent", "agent_id", "harness" };
    private static readonly HashSet<string> BodyControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "session_id", "sessionId", "prompt", "message", "idempotency_key", "idempotencyKey", "session_metadata", "agent_input",
        "claude_code", "codex", "effort", "claude_code.effort", "codex.effort", "max_turns", "maxTurns", "fallback_model", "fallbackModel"
    };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var models = new Dictionary<string, Model>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude_code"] = Model("claude_code", "Claude Code"), ["codex"] = Model("codex", "Codex")
        };
        foreach (var row in Array(Property(await TryGet(client, key, "v1/account/models", ct), "models")))
        {
            var harness = Harness(String(row, "harness"));
            if (String(row, "id") is not { Length: > 0 } model || harness is not ("claude_code" or "codex")) continue;
            var isDefault = Property(row, "is_default_agent_model").ValueKind == JsonValueKind.True;
            var id = isDefault ? harness : $"{harness}/{model}";
            var title = harness == "codex" ? "Codex" : "Claude Code";
            models[id] = Model(id, isDefault ? title : $"{title} {String(row, "display_name") ?? model}", String(row, "manufacturer"));
        }
        foreach (var agent in Array(Property(await TryGet(client, key, "v1/agents", ct), "agents")))
        {
            if (String(agent, "id") is not { Length: > 0 } id || !ValidId(id) || id.Contains('/')
                || Property(Property(Property(agent, "config"), "ellipsis"), "enabled").ValueKind == JsonValueKind.False) continue;
            var info = Property(Property(agent, "config"), "ellipsis");
            models[$"agent/{id}"] = Model($"agent/{id}", String(agent, "name") ?? String(info, "name") ?? id, description:
                String(agent, "description") ?? String(info, "description"), date: String(agent, "created_at"));
        }
        foreach (var model in models.Values.OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase)) yield return model;
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted complete) return complete.Response;
            if (part is ResponseFailed failed) return failed.Response;
            if (part is ResponseIncompleteEvent incomplete) return incomplete.Response;
        }
        throw new JsonException("Ellipsis returned no terminal result.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var model = request.Model ?? throw new ProviderRequestException("An Ellipsis model is required.");
        var target = model.Split('/', 2);
        var harness = Harness(target[0]);
        var saved = target[0].Equals("agent", StringComparison.OrdinalIgnoreCase);
        if (saved ? target.Length != 2 || !ValidId(target[1]) || target[1].Contains('/') : harness is not ("codex" or "claude_code"))
            throw new ProviderRequestException("Use an Ellipsis harness or agent/agent-id.", 422);
        var options = AgentWireMetadata.ScopedOptions(request, Id, OptionsReserved);
        var receipt = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "session_id");
        var sessionId = Option(options, "session_id", "sessionId") ?? String(receipt, "session_id");
        if (sessionId is not null && !ValidId(sessionId)) throw new ProviderRequestException("Invalid Ellipsis session ID.", 422);
        if (String(receipt, "target") is { } previous && String(receipt, "session_id") == sessionId && previous != model)
            throw new ProviderRequestException("The Ellipsis session belongs to a different model.", 422);
        var (prompt, images) = ReadTurn(request);
        using var client = clients.CreateClient(Id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var work = timeout.Token;
        var body = BuildBody(request, options, target, harness, saved, sessionId is not null, prompt, images);
        var created = sessionId is null;
        var previousPath = created ? null : $"v1/sessions/{Escape(sessionId!)}";
        // A continuation must not replay the previous turn if the message acknowledgement omits its turn ID.
        var previousRecords = previousPath is null ? [] : Array(Property(await TryGet(client, key, previousPath + "/records", work), "records")).ToArray();
        var startPath = previousPath is null ? (saved ? $"v1/agents/{Escape(target[1])}/sessions" : "v1/sessions") : previousPath + "/messages";
        var command = await Send(client, key, startPath, body, work);
        var session = ObjectOr(command, "session");
        if (created) sessionId = String(session, "id");
        if (sessionId is null || !ValidId(sessionId)) throw new JsonException("Ellipsis returned an invalid session ID.");
        var path = $"v1/sessions/{Escape(sessionId)}";
        var message = Property(command, "message");
        var turn = String(message, "turn_id") ?? String(command, "turn_id");
        var sequence = Math.Max(Long(command, "after_seq") ?? Long(message, "feed_seq") ?? 0,
            previousRecords.Select(row => Long(row, "feed_seq") ?? 0).DefaultIfEmpty().Max());
        var wire = new AgentResponses(model, Id);
        var feed = new Feed(wire, key, sessionId, turn, sequence) { Session = created ? session : Property(command, "session") };
        feed.Skip(previousRecords);
        yield return wire.Created();
        if (created)
            foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, ReceiptPrefix + sessionId, SessionTool,
                Safe(Element(new { session_id = sessionId, target = model, raw = session }), key)))) yield return part;

        await foreach (var frame in SocketFrames(client, key, path, sequence, work))
        {
            foreach (var part in feed.Frame(frame)) yield return part;
            if (feed.Terminal) break;
        }
        if (!feed.Terminal)
            do
            {
                var records = await Send(client, key, path + "/records", null, work);
                foreach (var row in Array(Property(records, "records")))
                    foreach (var part in feed.Record(row)) yield return part;
                feed.ApplySession(ObjectOr(await Send(client, key, path, null, work), "session"));
                if (!feed.Terminal) await Task.Delay(750, work);
            } while (!feed.Terminal);

        foreach (var part in feed.Close()) yield return part;
        var executions = await TryGet(client, key, path + "/executions", work);
        var execution = Array(Property(executions, "executions")).OrderBy(row => Long(row, "execution_index") ?? 0).LastOrDefault();
        var structured = Property(await TryGet(client, key, path + "/output", work), "output");
        if (structured.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            foreach (var part in wire.Text(Safe(structured, key).GetRawText())) yield return part;
        var tokens = Property(feed.Session, "tokens");
        if (tokens.ValueKind != JsonValueKind.Object) tokens = Property(execution, "tokens");
        var input = Long(tokens, "input_tokens") ?? Long(tokens, "input");
        var output = Long(tokens, "output_tokens") ?? Long(tokens, "output");
        var usage = input is null && output is null ? null : new ResponseUsage
        { InputTokens = TokenCount(input), OutputTokens = TokenCount(output), TotalTokens = TokenCount(input) + TokenCount(output) };
        var metadata = new
        {
            session_id = sessionId, target = model, last_feed_seq = feed.Sequence, turn_id = feed.Turn, session = SafeOptional(feed.Session, key),
            command = Safe(command, key), execution = SafeOptional(execution, key), structured_output = SafeOptional(structured, key), records = feed.Records
        };
        if (feed.Error is { } error) yield return wire.Failed(metadata, Safe(Element(error), key).GetString() ?? "Ellipsis execution failed.", usage);
        else if (feed.Cancelled) yield return wire.Incomplete(wire.Result("incomplete", metadata, usage));
        else yield return wire.Finished(metadata, usage);
    }

    private static Dictionary<string, JsonElement> BuildBody(ResponseRequest request, Dictionary<string, JsonElement> options, string[] target,
        string harness, bool saved, bool continuing, string prompt, JsonElement[] images)
    {
        var body = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in options)
            if (!BodyControls.Contains(name)) body[name] = value;
        if (continuing)
        {
            foreach (var startup in new[] { "lifecycle", "environment", "permissions", "repositories", "skills", "force_rebuild", "input", "output", "budget", "metadata" })
                body.Remove(startup);
            body["message"] = Element(prompt);
            body["idempotency_key"] = Element(Option(options, "idempotency_key", "idempotencyKey") ?? Guid.NewGuid().ToString("N"));
        }
        else if (saved)
        {
            if (!body.ContainsKey("input") && options.TryGetValue("agent_input", out var typed)) body["input"] = typed;
            if (!body.ContainsKey("input")) body["prompt"] = Element(prompt);
        }
        else
        {
            body.Remove("input");
            var settings = options.GetValueOrDefault(harness).ValueKind == JsonValueKind.Object
                ? options[harness].EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            if (target.Length == 2) NativeMediaOptions.Set(settings, "model", target[1]);
            NativeMediaOptions.Set(settings, "prompt", prompt);
            var effort = Option(options, "effort", $"{harness}.effort") ?? request.Reasoning?.Effort;
            if (effort is not null) NativeMediaOptions.Set(settings, "effort", effort);
            if (harness == "claude_code")
            {
                var max = options.GetValueOrDefault("max_turns", options.GetValueOrDefault("maxTurns"));
                if (max.ValueKind == JsonValueKind.Number) NativeMediaOptions.Set(settings, "max_turns", max);
                if (Option(options, "fallback_model", "fallbackModel") is { } fallback) NativeMediaOptions.Set(settings, "fallback_model", fallback);
            }
            body[harness] = Element(settings);
            body.TryAdd("lifecycle", Element(new { interactive = true }));
            if (request.Text is { } text)
            {
                var schema = Property(Property(Element(text), "format"), "schema");
                if (schema.ValueKind == JsonValueKind.Object) body.TryAdd("output", Element(new { json_schema = schema }));
            }
        }
        if (!continuing && options.TryGetValue("session_metadata", out var meta)) body["metadata"] = meta;
        if (images.Length > 0 && (!saved || continuing)) body["images"] = Element(Array(body.GetValueOrDefault("images")).Concat(images).ToArray());
        return body;
    }

    private static (string, JsonElement[]) ReadTurn(ResponseRequest request)
    {
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } raw ? raw.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("none" or "auto"))
            throw new ProviderRequestException("Ellipsis executes its configured tools, not client tools.", 422);
        var latest = request.Input?.Items?.LastOrDefault();
        if (latest is not null && latest is not ResponseInputMessage { Role: ResponseRole.User })
            throw new ProviderRequestException("Ellipsis requires a new user turn.", 422);
        var message = latest as ResponseInputMessage;
        var parts = message?.Content.Parts ?? [];
        var images = new List<JsonElement>();
        foreach (var part in parts)
        {
            if (part is InputTextPart) continue;
            var url = part switch { InputImagePart image => image.ImageUrl, InputFilePart file => file.FileData, _ => null };
            if (url is null || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Ellipsis accepts inline base64 image attachments.", 422);
            var fileData = EmbeddedAttachment.FromDataUrl(url, null);
            if (fileData.MediaType is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp"))
                throw new ProviderRequestException("Unsupported Ellipsis image type.", 422);
            images.Add(Element(new { media_type = fileData.MediaType, data = Convert.ToBase64String(fileData.Bytes) }));
        }
        var prompt = message?.Content.Text ?? request.Input?.Text ?? string.Join('\n', parts.OfType<InputTextPart>().Select(p => p.Text));
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Ellipsis requires a non-empty user prompt.", 422);
        return (prompt, images.ToArray());
    }

    private static async Task<JsonElement> Send(HttpClient client, string key, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path)
        { Content = body is null ? null : JsonContent.Create(body, options: Json) };
        request.Headers.Authorization = new("Bearer", key);
        using var reply = await NativeHttp.SendAsync(client, request, ct);
        return await reply.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
    }

    private static async Task<JsonElement> TryGet(HttpClient client, string key, string path, CancellationToken ct)
    {
        try { return await Send(client, key, path, null, ct); }
        catch (Exception e) when (e is HttpRequestException or JsonException) { return default; }
    }

    private static Model Model(string id, string name, string? owner = null, string? description = null, string? date = null) => new()
    { Id = id, Name = name, Type = "language", OwnedBy = owner ?? "Ellipsis", Description = description, Tags = ["agent"],
        Created = DateTimeOffset.TryParse(date, out var created) ? created.ToUnixTimeSeconds() : null };
    private static string Harness(string? name) => name?.Trim().ToLowerInvariant().Replace('-', '_') ?? "";
    private static bool ValidId(string value) => value.Length is > 0 and <= 256 && value is not ("." or "..") && !value.Any(char.IsControl);
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string? Option(Dictionary<string, JsonElement> options, params string[] names) => names.Select(name => options.GetValueOrDefault(name))
        .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
    private static long? Long(JsonElement raw, string field) => Property(raw, field) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var n) ? n : null;
    private static int TokenCount(long? number) => (int)Math.Clamp(number ?? 0, 0, int.MaxValue / 2);
    private static JsonElement ObjectOr(JsonElement raw, string field) => Property(raw, field) is { ValueKind: JsonValueKind.Object } value ? value : raw;
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);
    private static JsonElement? SafeOptional(JsonElement value, string key) => value.ValueKind == JsonValueKind.Undefined ? null : Safe(value, key);
}
