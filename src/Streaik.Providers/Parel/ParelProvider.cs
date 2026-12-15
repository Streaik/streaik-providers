using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ParelRegistration
{
    public static IServiceCollection AddParel(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ParelProvider.Id, "https://api.parel.sh/");
        return services.AddProvider<ParelProvider>(ParelProvider.Id);
    }
}

internal sealed class ParelProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "parel", SessionTool = "parel_session", ReceiptPrefix = "parel-session-";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "agent" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var result = await SendAsync(client, HttpMethod.Get, "agents", key, ct);
        foreach (var item in Rows(result, "agents"))
            if (String(item, "name") is { } name && ValidSegment(name))
                yield return new() { Id = name, Name = name, OwnedBy = "PAREL", Type = "language",
                    Description = String(item, "description"), Tags = ["agent"] };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseFailed failed) return failed.Response;
        }
        throw new EndOfStreamException("PAREL ended without a turn result.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var agent = request.Model;
        if (agent is null || !ValidSegment(agent)) throw new ProviderRequestException("Use a PAREL model of the form parel/{agent name or ID}.");
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        var items = request.Input?.Items ?? [];
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none")
            || request.Text is not null || request.Temperature is not (null or 1) || request.TopP is not null
            || request.Reasoning is not null || request.MaxOutputTokens is not null || request.MaxToolCalls is not null
            || !string.IsNullOrWhiteSpace(request.Instructions) || items.OfType<ResponseInputMessage>().Any(item => item.Role is ResponseRole.System or ResponseRole.Developer))
            throw new ProviderRequestException("PAREL uses the deployed agent's instructions, tools and model settings.", 422);
        if (items.Any(item => item is not (ResponseInputMessage or ResponseReasoningItem or ResponseFunctionCallOutputItem or ResponseMcpCallItem))
            || items.OfType<ResponseFunctionCallOutputItem>().Any(item => item.CallId?.StartsWith(ReceiptPrefix, StringComparison.Ordinal) != true)
            || items.OfType<ResponseMcpCallItem>().Any(item => item.Id?.StartsWith(ReceiptPrefix, StringComparison.Ordinal) != true
                || item.Name != SessionTool || item.ServerLabel != Id))
            throw new ProviderRequestException("PAREL does not accept client tool history.", 422);

        var options = ReadOptions(request, out var saved);
        var session = TakeString(options, "session_id");
        var idempotency = TakeString(options, "idempotency_key");
        var sessionBody = TakeObject(options, "session");
        var message = TakeObject(options, "message");
        foreach (var (name, value) in options) message[name] = value;
        var bodyKey = message.TryGetValue("idempotencyKey", out var keyValue) ? NonemptyString(keyValue, "idempotencyKey") : null;
        if (bodyKey is not null && idempotency is not null && bodyKey != idempotency)
            throw new ProviderRequestException("PAREL idempotency keys in metadata and message must match.");
        idempotency ??= bodyKey ?? Guid.NewGuid().ToString("N");
        if (idempotency.Length > 256 || idempotency.Any(c => c is < '!' or > '~'))
            throw new ProviderRequestException("Invalid PAREL idempotency key.");
        var historyReceipt = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "session_id");
        if (historyReceipt.ValueKind != JsonValueKind.Undefined) saved = historyReceipt;
        if (session is null && String(saved, "session_id") is { } previous)
        {
            if (String(saved, "agent") != agent) throw new ProviderRequestException("PAREL history belongs to a different agent.");
            session = previous;
        }
        if (session is not null && (!ValidSegment(session) || sessionBody.Count > 0))
            throw new ProviderRequestException("An existing PAREL session must have a valid ID and cannot use session creation options.");
        if (session is null && (items.OfType<ResponseInputMessage>().Any(item => item.Role == ResponseRole.Assistant)
            || items.OfType<ResponseInputMessage>().Count(item => item.Role == ResponseRole.User) > 1))
            throw new ProviderRequestException("PAREL history requires a session receipt or session_id.");

        var latest = items.OfType<ResponseInputMessage>().LastOrDefault();
        if (latest is not null && latest.Role != ResponseRole.User)
            throw new ProviderRequestException("PAREL requires a new user turn.");
        if (latest?.Content.Parts?.Any(part => part is not InputTextPart) == true)
            throw new ProviderRequestException("Use PAREL message.content provider metadata for native media parts.", 422);
        var prompt = latest is null ? request.Input?.Text : latest.Content.Text ?? string.Join('\n', (latest.Content.Parts ?? []).OfType<InputTextPart>().Select(p => p.Text));
        if (!message.ContainsKey("content") && !string.IsNullOrWhiteSpace(prompt)) NativeMediaOptions.Set(message, "content", prompt);
        if (!message.ContainsKey("content")) throw new ProviderRequestException("PAREL requires message content.");
        if (message.GetValueOrDefault("injectInFlight").ValueKind == JsonValueKind.True)
            throw new ProviderRequestException("PAREL injectInFlight does not create a separately identifiable turn.", 422);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        JsonElement sessionInfo;
        if (session is null)
        {
            NativeMediaOptions.Set(sessionBody, "agent", agent);
            sessionInfo = await SendAsync(client, HttpMethod.Post, "sessions", key, ct, sessionBody);
            session = Required(sessionInfo, "id");
        }
        else
        {
            sessionInfo = await SendAsync(client, HttpMethod.Get, SessionPath(session), key, ct);
            var agentInfo = await SendAsync(client, HttpMethod.Get, "agents/" + Uri.EscapeDataString(agent), key, ct);
            if (Required(sessionInfo, "agentId") != Required(agentInfo, "id"))
                throw new ProviderRequestException("PAREL session belongs to a different agent.");
        }

        var path = SessionPath(session);
        var before = Rows(await SendAsync(client, HttpMethod.Get, path + "/messages?view=chat", key, ct), "messages");
        var submitted = await SendAsync(client, HttpMethod.Post, path + "/messages", key, ct, message, idempotency);
        var receipt = new Dictionary<string, object?> { ["agent"] = agent, ["session_id"] = session,
            ["session"] = sessionInfo, ["submit"] = submitted, ["idempotency_key"] = idempotency };
        JsonElement Snapshot() => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(JsonSerializer.SerializeToElement(receipt, Json)), key);

        var wire = new AgentResponses(agent, Id);
        var handle = ReceiptPrefix + Guid.NewGuid().ToString("N");
        var toolIndex = wire.NextIndex;
        var initial = Snapshot();
        yield return wire.Created();
        yield return wire.StartTool(new() { Id = handle, Name = SessionTool, ServerLabel = Id, Status = "in_progress", Arguments = initial.GetRawText() });
        yield return wire.InProgress(initial);

        var status = Required(submitted, "status");
        string? text;
        string? failure = null;
        if (status == "executed")
        {
            var result = Property(submitted, "result");
            if (result.ValueKind != JsonValueKind.Object) throw new JsonException("PAREL command receipt is missing its result.");
            if (Property(result, "ok").ValueKind == JsonValueKind.False) failure = String(result, "error") ?? "PAREL command failed.";
            text = String(result, "reply");
        }
        else
        {
            if (status is not ("accepted" or "queued")) throw new JsonException("PAREL returned an unknown message status.");
            var (turnId, turn) = await WaitForTurnAsync(client, path, submitted, idempotency, key, ct);
            receipt["turn"] = turn;
            receipt["turn_id"] = turnId;
            text = null;
            if (String(turn, "status") != "completed")
                failure = String(turn, "errorMessage") ?? String(turn, "errorCode") ?? "PAREL turn did not complete.";
            else
            {
                var history = await SendAsync(client, HttpMethod.Get, path + "/messages?view=chat", key, ct);
                receipt["messages"] = history;
                text = Reply(before, Rows(history, "messages"), String(submitted, "inputId"), turnId, status == "queued");
            }
        }

        var final = Snapshot();
        // Keep the receipt even for a failed provider turn, so clients can recover the session ID.
        yield return wire.EndTool(toolIndex, AgentWireMetadata.Activity(Id, handle, SessionTool, final, initial));
        if (failure is not null)
        {
            yield return wire.Failed(final, ProviderErrorText.Sanitize(failure, [key]) ?? "PAREL turn failed.");
            yield break;
        }
        if (!string.IsNullOrEmpty(text))
            foreach (var part in wire.Text(text == key || key.Length >= 8 ? text.Replace(key, "[redacted]", StringComparison.Ordinal) : text)) yield return part;
        yield return wire.Finished(final);
    }

    private static async Task<(string Id, JsonElement Turn)> WaitForTurnAsync(HttpClient client, string path, JsonElement submitted,
        string idempotency, string key, CancellationToken ct)
    {
        var id = String(submitted, "turnId");
        for (var attempt = 0; attempt < 120; attempt++)
        {
            if (id is null)
                try
                {
                    var lookup = await SendAsync(client, HttpMethod.Get, path + "/turns?by_idempotency_key=" + Uri.EscapeDataString(idempotency), key, ct);
                    id = String(lookup, "turnId") ?? String(lookup, "id");
                }
                catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { }
            if (id is not null)
            {
                if (!ValidSegment(id)) throw new JsonException("PAREL returned an invalid turn ID.");
                var turn = await SendAsync(client, HttpMethod.Get, "turns/" + Uri.EscapeDataString(id), key, ct);
                var status = Required(turn, "status");
                if (status is "completed" or "error" or "cancelled") return (id, turn);
                if (status is not ("queued" or "running" or "paused")) throw new JsonException("PAREL returned an unknown turn status.");
            }
            if (attempt < 119) await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        throw new TimeoutException("Timed out waiting for the PAREL turn.");
    }

    private static string Reply(JsonElement[] before, JsonElement[] history, string? inputId, string turnId, bool queued)
    {
        var matched = Texts(history.Where(row => String(row, "turnId") == turnId));
        if (matched.Length > 0) return string.Join('\n', matched);
        if (queued || history.Any(row => String(row, "role") == "assistant" && String(row, "turnId") is not null))
            throw new IOException("PAREL could not associate an assistant reply with the completed turn.");

        var start = inputId is null ? -1 : System.Array.FindIndex(history, item => String(item, "id") == inputId && String(item, "role") == "user");
        if (start < 0 && inputId is null && history.Length >= before.Length && before.Zip(history).All(pair => JsonElement.DeepEquals(pair.First, pair.Second))
            && history.Skip(before.Length).Count(row => String(row, "role") == "user") == 1)
            start = System.Array.FindIndex(history, before.Length, item => String(item, "role") == "user");
        if (start >= 0)
        {
            var replies = Texts(history.Skip(start + 1).TakeWhile(row => String(row, "role") != "user"));
            if (replies.Length > 0) return string.Join('\n', replies);
        }
        throw new IOException("PAREL completed the turn without an identifiable assistant reply.");

        static string[] Texts(IEnumerable<JsonElement> rows) => rows.Where(row => String(row, "role") == "assistant")
            .Select(row => String(row, "content") ?? string.Concat(Array(Property(row, "parts")).Where(part => String(part, "type") == "text")
                .Select(part => String(part, "text")))).Where(value => value.Length > 0).ToArray();
    }

    private static Dictionary<string, JsonElement> ReadOptions(ResponseRequest request, out JsonElement receipt)
    {
        var properties = request.AdditionalProperties;
        var legacy = properties?.GetValueOrDefault("providerMetadata") ?? default;
        if (legacy.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            throw new ProviderRequestException("providerMetadata must be an object.");
        var value = Property(legacy, Id);
        receipt = IsReceipt(value) ? value : default;
        var result = receipt.ValueKind == JsonValueKind.Undefined && value.ValueKind != JsonValueKind.Undefined
            ? NativeMediaOptions.Read(Id, new Dictionary<string, JsonElement> { [Id] = value }, Reserved) : [];
        var direct = properties?.GetValueOrDefault(Id) ?? default;
        var extras = properties;
        if (IsReceipt(direct))
        {
            receipt = direct;
            extras = new(properties!, StringComparer.Ordinal);
            extras.Remove(Id);
        }
        foreach (var (name, option) in NativeMediaOptions.Read(Id, extras?.Where(pair => pair.Key == Id || pair.Key == "providerOptions")
            .ToDictionary(), Reserved)) result[name] = option;
        return result;

        static bool IsReceipt(JsonElement data) => String(data, "agent") is not null && String(data, "session_id") is not null
            && Property(data, "submit").ValueKind == JsonValueKind.Object;
    }

    private static Dictionary<string, JsonElement> TakeObject(Dictionary<string, JsonElement> body, string name)
    {
        if (!body.Remove(name, out var value)) return [];
        if (value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"PAREL {name} must be an object.");
        return value.EnumerateObject().ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
    }

    private static string? TakeString(Dictionary<string, JsonElement> body, string name)
        => body.Remove(name, out var value) ? NonemptyString(value, name) : null;

    private static string NonemptyString(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text : throw new ProviderRequestException($"PAREL {name} must be a nonempty string.");

    private static string Required(JsonElement body, string name)
        => String(body, name) is { Length: > 0 } value ? value : throw new JsonException($"PAREL response is missing {name}.");

    private static JsonElement[] Rows(JsonElement body, string label)
        => body.ValueKind == JsonValueKind.Array ? body.EnumerateArray().ToArray() : throw new JsonException($"Expected a PAREL {label} array.");

    private static bool ValidSegment(string value) => value.Length <= 256 && !string.IsNullOrWhiteSpace(value)
        && value is not ("." or "..") && !value.Any(c => char.IsControl(c) || c is '/' or '\\');

    private static string SessionPath(string session) => ValidSegment(session) ? "sessions/" + Uri.EscapeDataString(session)
        : throw new JsonException("PAREL returned an invalid session ID.");

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, string path, string key,
        CancellationToken ct, object? body = null, string? idempotency = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", key);
        if (idempotency is not null) request.Headers.Add("Idempotency-Key", idempotency);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }
}
