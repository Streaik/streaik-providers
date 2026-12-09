using System.Globalization;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AgentSkyRegistration
{
    public static IServiceCollection AddAgentSky(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AgentSkyProvider.Id, "https://agentsky.dev/api/v1/");
        return services.AddProvider<AgentSkyProvider>(AgentSkyProvider.Id);
    }
}

internal sealed partial class AgentSkyProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "agentsky";
    internal const string SessionTool = "agentsky_session";
    internal const string ReceiptPrefix = "agentsky-session-";
    private const int ReconnectLimit = 5;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var result = await JsonAsync(client, HttpMethod.Get, "agents", key, null, ct);
        foreach (var agent in Array(Property(result, "agents")))
        {
            if (String(agent, "slug") is not { Length: > 0 } slug || string.IsNullOrWhiteSpace(slug) || True(agent, "archived")) continue;
            var type = String(agent, "agentType");
            var llm = String(agent, "llm");
            var name = String(agent, "displayName") ?? String(agent, "name") ?? slug;
            yield return new() { Id = slug, Name = name, Type = "language", OwnedBy = type ?? "AgentSky",
                Description = llm is null ? $"AgentSky agent '{slug}'." : $"AgentSky {type ?? "agent"} agent '{slug}' using {llm}.",
                Created = DateTimeOffset.TryParse(String(agent, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var created)
                    ? created.ToUnixTimeSeconds() : null,
                Tags = new[] { "agent", type, llm }.OfType<string>().Where(tag => !string.IsNullOrWhiteSpace(tag)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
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
        throw new EndOfStreamException("AgentSky ended without a turn result.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var agent = request.Model;
        if (string.IsNullOrWhiteSpace(agent)) throw new ProviderRequestException("AgentSky requires an agent slug.");
        if (request.Tools?.Any() == true || request.Input?.Items?.Any(item => item is ResponseFunctionCallItem
                || item is ResponseFunctionCallOutputItem tool && tool.CallId?.StartsWith(ReceiptPrefix, StringComparison.Ordinal) != true) == true)
            throw new ProviderRequestException("AgentSky executes tools inside its agent; caller tools are not supported.", 422);
        var parts = InputParts(request);
        if (parts.Length == 0) throw new ProviderRequestException("AgentSky requires a nonempty latest user message.");

        var options = AgentResponses.Options(request, Id);
        var session = OptionString(options, "session_id", "sessionId");
        var receipt = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "session_id");
        if (String(receipt, "session_id") is { } preceding)
        {
            if (String(receipt, "agent") != agent) throw new ProviderRequestException("AgentSky history belongs to a different agent.");
            if (session is not null && session != preceding) throw new ProviderRequestException("AgentSky session_id conflicts with the receipt.");
            session = preceding;
        }
        var idempotency = OptionString(options, "idempotency_key");
        var interrupt = Take(options, "interrupt_on_cancel").ValueKind == JsonValueKind.True;
        var delete = Take(options, "delete_session").ValueKind == JsonValueKind.True;
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var createdSession = session is null;
        JsonElement? sessionData = null;
        if (createdSession)
        {
            var body = CreateBody(request, options);
            var created = await JsonAsync(client, HttpMethod.Post, "sessions", key, body, ct);
            sessionData = Property(created, "session") is { ValueKind: JsonValueKind.Object } nested ? nested : created;
            session = String(sessionData.Value, "id") ?? throw new JsonException("AgentSky returned no session ID.");
        }
        var path = SessionPath(session!);
        var output = new AgentResponses(agent, Id);
        var turn = new Turn(output, session!, agent, key);
        HttpResponseMessage? live = null;
        try
        {
            await foreach (var item in HistoryAsync(client, path, key, ct))
                if (String(item, "id") is { Length: > 0 } id) turn.Seen.Add(id);
            live = await OpenStreamAsync(client, path, key, ct);
            using (var message = Request(HttpMethod.Post, path + "/messages", key, new { parts }))
            {
                if (idempotency is not null) message.Headers.TryAddWithoutValidation("Idempotency-Key", idempotency);
                using var accepted = await NativeHttp.SendAsync(client, message, ct);
            }

            yield return output.Created();
            var reconnects = 0;
            while (turn.Terminal is null)
            {
                if (live is not null)
                {
                    await using var frames = ReadFramesAsync(live, ct).GetAsyncEnumerator(ct);
                    while (turn.Terminal is null)
                    {
                        bool next;
                        try { next = await frames.MoveNextAsync(); }
                        catch (Exception error) when (!ct.IsCancellationRequested && error is IOException or HttpRequestException) { break; }
                        if (!next) break;
                        foreach (var evt in turn.Apply(frames.Current)) yield return evt;
                    }
                    live.Dispose();
                    live = null;
                }
                if (turn.Terminal is not null) break;
                ct.ThrowIfCancellationRequested();
                if (++reconnects > ReconnectLimit) throw new EndOfStreamException("AgentSky disconnected without a terminal event.");
                if (reconnects > 1) await Task.Delay(TimeSpan.FromMilliseconds(250 * (reconnects - 1)), ct);
                // Subscribe first so events emitted during history replay are not lost.
                try { live = await OpenStreamAsync(client, path, key, ct); }
                catch (Exception error) when (!ct.IsCancellationRequested && error is IOException or HttpRequestException) { }
                await foreach (var raw in HistoryAsync(client, path, key, ct))
                {
                    foreach (var evt in turn.Apply(raw)) yield return evt;
                    if (turn.Terminal is not null) break;
                }
            }

            foreach (var evt in turn.CloseTools()) yield return evt;
            var metadata = turn.Metadata(sessionData is { } snapshot ? turn.Safe(snapshot) : null);
            if (!(delete && createdSession))
                foreach (var evt in output.Tool(AgentWireMetadata.Activity(Id, ReceiptPrefix + session, SessionTool,
                    JsonSerializer.SerializeToElement(new { session_id = session, agent }, Json)))) yield return evt;
            if (turn.Error is { } errorText) yield return output.Failed(metadata, errorText);
            else if (turn.Interrupted)
            {
                var incomplete = output.Result("incomplete", metadata);
                incomplete.IncompleteDetails = JsonSerializer.SerializeToElement(new { reason = "cancelled" }, Json);
                yield return output.Incomplete(incomplete);
            }
            else yield return output.Finished(metadata);
        }
        finally
        {
            live?.Dispose();
            if (interrupt && ct.IsCancellationRequested) await CleanupAsync(client, path + "/interrupt", key, HttpMethod.Post);
            if (delete && createdSession) await CleanupAsync(client, path, key, HttpMethod.Delete);
        }
    }

    private static string SessionPath(string id) => id.Length is 0 or > 512 || id is "." or ".." || id.Any(char.IsControl)
        ? throw new ProviderRequestException("Invalid AgentSky session ID.") : "sessions/" + Uri.EscapeDataString(id);

    private static async IAsyncEnumerable<JsonElement> HistoryAsync(HttpClient client, string path, string key, [EnumeratorCancellation] CancellationToken ct)
    {
        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var page = await JsonAsync(client, HttpMethod.Get, path + "/events?limit=500" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), key, null, ct);
            foreach (var element in Array(Property(page, "events"))) yield return element;
            if (!True(page, "hasMore")) yield break;
            cursor = String(page, "cursor");
            if (string.IsNullOrWhiteSpace(cursor) || !cursors.Add(cursor)) throw new JsonException("AgentSky returned an invalid history cursor.");
        }
    }

    private static async IAsyncEnumerable<JsonElement> ReadFramesAsync(HttpResponseMessage response, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (string.IsNullOrWhiteSpace(frame.Data)) continue;
            var value = ParseFrame(frame.Data, frame.EventType, frame.EventId);
            if (value.ValueKind == JsonValueKind.Object) yield return value;
        }
    }

    private static JsonElement ParseFrame(string value, string? eventType, string? eventId)
    {
        try
        {
            var raw = JsonSerializer.Deserialize<JsonElement>(value);
            if (raw.ValueKind != JsonValueKind.Object) return default;
            if (Property(raw, "type").ValueKind != JsonValueKind.Undefined && Property(raw, "id").ValueKind != JsonValueKind.Undefined) return raw;
            var fields = raw.EnumerateObject().ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(eventType) && eventType != "message") fields.TryAdd("type", JsonSerializer.SerializeToElement(eventType));
            if (!string.IsNullOrWhiteSpace(eventId)) fields.TryAdd("id", JsonSerializer.SerializeToElement(eventId));
            return JsonSerializer.SerializeToElement(fields, Json);
        }
        catch (JsonException) { return default; }
    }

    private static async Task<HttpResponseMessage> OpenStreamAsync(HttpClient client, string path, string key, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, path + "/stream", key);
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.CacheControl = new() { NoCache = true };
        return await NativeHttp.SendAsync(client, request, ct);
    }

    private static async Task<JsonElement> JsonAsync(HttpClient client, HttpMethod method, string path, string key, object? body, CancellationToken ct)
    {
        using var request = Request(method, path, key, body);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static async Task CleanupAsync(HttpClient client, string path, string key, HttpMethod method)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = Request(method, path, key);
        try { using var response = await NativeHttp.SendAsync(client, request, timeout.Token); }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { }
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string key, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body, options: Json) };
        request.Headers.Authorization = new("Bearer", key);
        return request;
    }

    private static bool True(JsonElement value, string field) => Property(value, field).ValueKind == JsonValueKind.True;
}
