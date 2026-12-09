using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AmpersandRegistration
{
    public static IServiceCollection AddAmpersand(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AmpersandProvider.Id, "https://ampersand.humansand.ai/v1/");
        return services.AddProvider<AmpersandProvider>(AmpersandProvider.Id);
    }
}

internal sealed partial class AmpersandProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "ampersand";
    internal const string SessionTool = "ampersand_session";
    internal const string ReceiptPrefix = "ampersand-session-";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var raw = await ReadAsync(client, HttpMethod.Get, "models", key, null, ct);
        foreach (var model in Data(raw))
        {
            var id = Required(model, "id");
            yield return new() { Id = id, Name = id, OwnedBy = String(model, "owned_by") ?? "Ampersand", Type = "language", Tags = ["agent"] };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var evt in StreamResponseAsync(request, headers, ct))
        {
            if (evt is ResponseCompleted done) return done.Response;
            if (evt is ResponseFailed failed) return failed.Response;
            if (evt is ResponseIncompleteEvent incomplete) return incomplete.Response;
        }
        throw new EndOfStreamException("Ampersand ended without a turn result.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model;
        if (string.IsNullOrWhiteSpace(model)) throw new ProviderRequestException("Ampersand requires a model.");
        if (request.Temperature is not (null or 1) || request.TopP is not null || request.MaxToolCalls is not null || request.ParallelToolCalls is not null
            || request.ToolChoice is not null && Choice(request.ToolChoice) is not ("auto" or "none"))
            throw new ProviderRequestException("Ampersand generation settings must use native agent options.", 422);

        var key = RequiredKey(credentials, Id);
        var body = Options(request);
        var session = TakeString(body, "session_id");
        var saved = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "session_id");
        if (saved.ValueKind != JsonValueKind.Undefined)
        {
            var savedModel = String(saved, "model");
            if (savedModel != model && savedModel != $"{Id}/{model}") throw new ProviderRequestException("Ampersand history belongs to a different model.");
            var preceding = Required(saved, "session_id");
            if (session is not null && session != preceding) throw new ProviderRequestException("Ampersand session_id conflicts with the receipt.");
            session = preceding;
        }
        var idempotencyKey = TakeString(body, "idempotency_key");
        var pollOnly = body.Remove("pollOnly", out var poll) && (poll.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? poll.GetBoolean() : throw new ProviderRequestException("Ampersand pollOnly must be a boolean."));
        if (pollOnly && (session is null || body.Count != 0 || idempotencyKey is not null))
            throw new ProviderRequestException("Ampersand pollOnly requires an existing session without update options.");

        var output = new AgentResponses(model, Id);
        using var client = clients.CreateClient(Id);
        string? after = null;
        HttpRequestMessage streamRequest;
        if (session is null)
        {
            if (idempotencyKey is not null || body.ContainsKey("events"))
                throw new ProviderRequestException("Ampersand events and idempotency_key require an existing session.");
            if (request.Input?.Items?.OfType<ResponseInputMessage>().Any(item => item.Role == ResponseRole.Assistant) == true)
                throw new ProviderRequestException("Ampersand assistant history requires a session receipt or session_id.");
            ConfigureAgent(request, body);
            if (!body.ContainsKey("input"))
            {
                var messages = Messages(request, false);
                if (messages.Count == 0) throw new ProviderRequestException("Ampersand requires nonempty input.");
                body["input"] = Element(messages);
            }
            body["stream"] = Element(true);
            streamRequest = Request(HttpMethod.Post, "agents/sessions", key, body);
        }
        else
        {
            var path = SessionPath(session);
            var current = await ReadAsync(client, HttpMethod.Get, path, key, null, ct);
            if (String(Property(current, "agent"), "model") is { } currentModel && currentModel != model)
                throw new ProviderRequestException("Ampersand session belongs to a different model.");
            if (!pollOnly)
            {
                var latest = await ReadAsync(client, HttpMethod.Get, path + "/items?limit=1&order=desc", key, null, ct);
                after = Data(latest).Select(item => Required(item, "id")).FirstOrDefault();
                var events = InputEvents(request, session, current, body);
                if (body.Count > 0) await ReadAsync(client, HttpMethod.Post, path, key, body, ct);
                using var submit = Request(HttpMethod.Post, path + "/events", key, new { events });
                if (!submit.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey ?? Guid.NewGuid().ToString("N")))
                    throw new ProviderRequestException("Invalid Ampersand idempotency key.");
                using var accepted = await NativeHttp.SendAsync(client, submit, ct);
                if (accepted.StatusCode != HttpStatusCode.Accepted) throw new IOException("Ampersand event submission must return HTTP 202.");
            }
            streamRequest = Request(HttpMethod.Get, path + "/events", key);
        }

        var seen = new HashSet<(string, int)>();
        var nativeEvents = new List<JsonElement>();
        var receiptIndex = -1;
        using (streamRequest)
        {
            streamRequest.Headers.Accept.ParseAdd("text/event-stream");
            using var upstream = await NativeHttp.SendAsync(client, streamRequest, ct);
            await using var stream = await upstream.Content.ReadAsStreamAsync(ct);
            yield return output.Created();
            var ended = false;
            await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct))
            {
                if (string.IsNullOrWhiteSpace(frame.Data)) continue;
                var raw = JsonSerializer.Deserialize<JsonElement>(frame.Data);
                if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Ampersand stream event.");
                var safe = Safe(raw, key);
                var type = String(raw, "type") ?? frame.EventType;
                nativeEvents.Add(safe);
                if (Property(raw, "session") is { ValueKind: JsonValueKind.Object } snapshot)
                {
                    var id = Required(snapshot, "id");
                    if (session is not null && session != id) throw new JsonException("Ampersand event belongs to a different session.");
                    session = id;
                    if (receiptIndex < 0)
                    {
                        receiptIndex = output.NextIndex;
                        yield return output.StartTool(new() { Id = ReceiptPrefix + session, Name = SessionTool, ServerLabel = Id,
                            Status = "in_progress", Arguments = Element(new { model = $"{Id}/{model}", session_id = session }).GetRawText() });
                    }
                }
                yield return output.InProgress(new { session_id = session, @event = safe });
                if (type == "error")
                {
                    yield return output.Failed(new { session_id = session, events = nativeEvents }, "Ampersand stream failed.");
                    yield break;
                }
                if (type == "agent.session.turn.output_text.done")
                {
                    if (Required(raw, "session_id") != session) throw new JsonException("Ampersand output belongs to a different session.");
                    var index = Property(raw, "content_index");
                    if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var number) || number < 0)
                        throw new JsonException("Ampersand output has an invalid content_index.");
                    if (seen.Add((Required(raw, "item_id"), number)))
                        foreach (var evt in output.Text(String(safe, "text") ?? throw new JsonException("Ampersand returned no final text."))) yield return evt;
                }
                if (type is "agent.session.idle" or "agent.session.failed" or "agent.session.requires_action") { ended = true; break; }
            }
            if (!ended || session is null) throw new EndOfStreamException("Ampersand stream ended without a terminal session event.");
        }

        var sessionPath = SessionPath(session);
        var final = await ReadAsync(client, HttpMethod.Get, sessionPath, key, null, ct);
        var turns = await ReadAsync(client, HttpMethod.Get, sessionPath + "/turns?limit=1&order=desc", key, null, ct);
        var status = Required(final, "status");
        if (status is not ("idle" or "requires_action" or "failed")) throw new IOException("Ampersand resumed before its final result could be read.");
        var turnStatus = String(Data(turns).FirstOrDefault(), "status");
        var items = await ListItemsAsync(client, sessionPath + "/items", key, after, ct);
        var receipt = Element(new { model = $"{Id}/{model}", session_id = session, session = Safe(final, key),
            turns = Safe(turns, key), items = items.Select(item => Safe(item, key)).ToArray(), events = nativeEvents });
        var receiptItem = AgentWireMetadata.Activity(Id, ReceiptPrefix + session, SessionTool, receipt, new { model = $"{Id}/{model}", session_id = session });
        if (receiptIndex >= 0) yield return output.EndTool(receiptIndex, receiptItem);
        else foreach (var evt in output.Tool(receiptItem)) yield return evt;

        foreach (var item in items.Where(item => String(item, "type") == "message" && String(item, "role") == "assistant"))
        {
            var index = 0;
            foreach (var part in RequiredArray(item, "content"))
            {
                var number = index++;
                if (String(part, "type") != "output_text" || !seen.Add((Required(item, "id"), number))) continue;
                foreach (var evt in output.Text(String(Safe(part, key), "text") ?? throw new JsonException("Ampersand returned no output text."))) yield return evt;
            }
        }
        foreach (var action in RequiredArray(final, "required_actions"))
        {
            ValidateAction(action);
            var callId = CallId(session, action);
            var safe = Safe(action, key);
            var arguments = Property(safe, "arguments");
            foreach (var evt in output.Function(new() { Id = "fc_" + callId, CallId = callId, Name = Required(safe, "name"),
                Arguments = arguments.ValueKind == JsonValueKind.String ? arguments.GetString()! : arguments.ValueKind == JsonValueKind.Undefined ? "{}" : arguments.GetRawText(),
                Status = "completed" })) yield return evt;
        }
        var usage = Property(Safe(final, key), "usage") is { ValueKind: JsonValueKind.Object } value ? value.Deserialize<ResponseUsage>(ResponseJson.Default) : null;
        if (status == "failed" || turnStatus is "failed" or "cancelled") yield return output.Failed(receipt, "Ampersand session or turn failed.", usage);
        else if (status == "requires_action" || turnStatus == "completed") yield return output.Finished(receipt, usage);
        else yield return output.Incomplete(output.Result("incomplete", receipt, usage));
    }

    private static async Task<List<JsonElement>> ListItemsAsync(HttpClient client, string path, string key, string? after, CancellationToken ct)
    {
        List<JsonElement> items = [];
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        if (after is not null) cursors.Add(after);
        while (true)
        {
            var result = await ReadAsync(client, HttpMethod.Get, path + "?limit=100&order=asc" + (after is null ? "" : "&after=" + Uri.EscapeDataString(after)), key, null, ct);
            items.AddRange(Data(result));
            var more = Property(result, "has_more");
            if (more.ValueKind == JsonValueKind.False) return items;
            if (more.ValueKind != JsonValueKind.True || !cursors.Add(after = Required(result, "last_id")))
                throw new JsonException("Invalid Ampersand pagination cursor.");
        }
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, HttpMethod method, string path, string key, object? body, CancellationToken ct)
    {
        using var request = Request(method, path, key, body);
        using var result = await NativeHttp.SendAsync(client, request, ct);
        return await NativeHttp.ReadAsync<JsonElement>(result, Json, ct);
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string key, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body, options: Json) };
        request.Headers.Authorization = new("Bearer", key);
        if (path != "models") request.Headers.Add("OpenAI-Beta", "agents=v1");
        return request;
    }

    private static string SessionPath(string id) => id is "." or ".." || id.Length > 512 || id.Any(char.IsControl)
        ? throw new ProviderRequestException("Invalid Ampersand session ID.") : "agents/sessions/" + Uri.EscapeDataString(id);
    private static string Required(JsonElement value, string field) => String(value, field) is { Length: > 0 } text ? text : throw new JsonException($"Ampersand requires {field}.");
    private static IEnumerable<JsonElement> RequiredArray(JsonElement value, string field) => Property(value, field) is { ValueKind: JsonValueKind.Array } array
        ? Array(array) : throw new JsonException($"Ampersand requires a {field} array.");
    private static IEnumerable<JsonElement> Data(JsonElement value) => RequiredArray(value, "data");
    private static JsonElement Element(object? value) => JsonSerializer.SerializeToElement(value, Json);
    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);
    private static string? Choice(object value) => value is JsonElement { ValueKind: JsonValueKind.String } json ? json.GetString() : value as string;
    private static string CallId(string session, JsonElement action) => "ampersand_" + WebEncoders.Base64UrlEncode(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { session, Required(action, "turn_id"), Required(action, "call_id") }))));
}
