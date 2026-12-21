using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class T0Registration
{
    public static IServiceCollection AddT0(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, T0Provider.Id, "https://api.t0.sikasio.com/v1/");
        return services.AddProvider<T0Provider>(T0Provider.Id);
    }
}

internal sealed record T0Session(string Item, string Model, string Session, long? Sequence);

internal interface IT0SessionReceipts
{
    void EnsureAvailable();
    string Write(T0Session session);
    T0Session Read(string token);
}

internal sealed class T0Provider(IHttpClientFactory clients, IProviderCredentials credentials, IT0SessionReceipts? protection = null)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "t0", SessionTool = "t0_session", ReceiptPrefix = "t0-session-";
    private static readonly string[] Tiers = ["light", "flash", "core", "max"];
    private static readonly HashSet<string> SessionOptions = new(StringComparer.Ordinal) { "name", "idle_timeout", "ttl", "env" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        await Task.CompletedTask;
        foreach (var tier in Tiers)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = tier, Name = $"T0 {tier}", OwnedBy = "T0", Type = "language", Tags = ["agent"] };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseFailed failed) return failed.Response;
            if (part is ResponseIncompleteEvent incomplete) return incomplete.Response;
        }
        throw new JsonException("T0 returned no terminal response.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var model = request.Model;
        if (!Tiers.Contains(model, StringComparer.Ordinal)) throw new ProviderRequestException("Unknown T0 model tier.", 422);
        var text = AgentResponses.LatestText(request);
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("T0 requires a new text message.", 422);
        var options = AgentWireMetadata.ScopedOptions(request, Id, new HashSet<string>(StringComparer.Ordinal));
        if (options.Keys.Any(name => !SessionOptions.Contains(name)))
            throw new ProviderRequestException("T0 only accepts name, idle_timeout, ttl and env as session options; the selected model sets the tier.", 422);

        var receipts = protection ?? throw new ProviderRequestException("This gateway has not configured protected T0 session receipts.", 501);
        receipts.EnsureAvailable();
        var previous = ReadSession(request, receipts);
        var session = previous?.Session;
        var cursor = previous?.Sequence;
        using var client = clients.CreateClient(Id);
        if (session is not null)
        {
            if (!Identifier(session) || previous!.Model != model)
                throw new ProviderRequestException("This T0 session belongs to a different tier or its receipt is invalid.", 422);
        }
        else
        {
            options["model"] = Element(model);
            var created = await SendAsync(client, key, "sessions", options, ct);
            session = UpstreamId(created, "id");
        }

        var path = "sessions/" + Uri.EscapeDataString(session);
        var admitted = await SendAsync(client, key, path + "/messages", new { content = text, stream = true }, ct);
        var turn = UpstreamId(admitted, "turn_id");
        if (String(admitted, "session_id") is { } admittedSession && admittedSession != session)
            throw new JsonException("T0 admitted a turn in a different session.");

        var wire = new AgentResponses(model!, Id);
        var receiptId = ReceiptPrefix + Guid.NewGuid().ToString("N");
        var terminal = false;
        var started = false;
        var usage = default(JsonElement);
        var answer = new StringBuilder();
        var visibleLength = 0;
        int? index = null;
        string? failure = null;
        string? status = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            yield return wire.Created();
            foreach (var part in wire.Tool(Receipt(receiptId))) yield return part;
            for (var attempt = 0; attempt < 4 && !terminal && failure is null; attempt++)
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), deadline.Token);
                using var message = new HttpRequestMessage(HttpMethod.Get, path + "/events");
                message.Headers.Authorization = new("Bearer", key);
                message.Headers.Accept.ParseAdd("text/event-stream");
                if (cursor is { } after) message.Headers.TryAddWithoutValidation("Last-Event-ID", after.ToString(CultureInfo.InvariantCulture));
                using var response = await OpenAsync(client, message, deadline.Token);
                if (response is null) continue;
                await using var frames = NativeHttp.ReadSseFramesAsync(response, deadline.Token, dispatchTrailingFrame: false).GetAsyncEnumerator(deadline.Token);
                while (await NextAsync(frames, deadline.Token))
                {
                    var frame = frames.Current;
                    if (frame.Data == "[DONE]") break;
                    var payload = JsonSerializer.Deserialize<JsonElement>(frame.Data);
                    var kind = String(payload, "type") ?? frame.Event;
                    if (kind is null or "connected" or "heartbeat") continue;
                    var sequence = Number(payload, "seq");
                    if (long.TryParse(frame.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var eventId))
                    {
                        if (sequence is not null && sequence != eventId) throw new JsonException("T0 event ID does not match its sequence.");
                        sequence = eventId;
                    }
                    if (sequence is { } next)
                    {
                        if (cursor is { } old && next <= old) continue;
                        if (started && cursor is { } before && next - before > 1)
                        {
                            failure = "T0's replay window no longer contains all events for this turn.";
                            break;
                        }
                        cursor = next;
                    }

                    if (String(payload, "session_id") is { } eventSession && eventSession != session) continue;
                    var data = Property(payload, "data") is { ValueKind: JsonValueKind.Object } body ? body : payload;
                    var eventTurn = String(payload, "turn_id") ?? String(data, "turn_id");
                    if (eventTurn != turn && !(eventTurn is null && (kind is "session.expired" or "error" || started && kind == "file.changed"))) continue;
                    if (kind == "turn.started") started = true;
                    else if (kind == "text.delta" && String(data, "text") is { Length: > 0 } delta)
                    {
                        if (!started)
                        {
                            failure = "T0's replay window no longer contains the start of this turn.";
                            break;
                        }
                        started = true;
                        if (index is null)
                        {
                            index = wire.NextIndex;
                            foreach (var part in wire.StartText()) yield return part;
                        }
                        answer.Append(delta);
                        var visible = AgentWireMetadata.VisibleText(answer.ToString(), key);
                        if (visible.Length > visibleLength)
                        {
                            yield return wire.TextDelta(index.Value, visible[visibleLength..]);
                            visibleLength = visible.Length;
                        }
                    }
                    else if (kind is "tool.started" or "tool.output" or "file.changed")
                    {
                        var activity = NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(data), key);
                        foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"t0-event-{Guid.NewGuid():N}", kind, activity))) yield return part;
                    }
                    else if (kind is "turn.completed" or "turn.interrupted" or "turn.cancelled" or "session.expired" or "error")
                    {
                        terminal = true;
                        status = String(data, "status") ?? kind;
                        usage = Property(data, "usage");
                        if (kind is "session.expired" or "error") failure = kind == "session.expired" ? "The T0 session expired." : "T0 reported a turn error.";
                        else if (kind == "turn.completed" && !started) failure = "T0's replay window no longer contains the start of this turn.";
                        break;
                    }
                }
            }
            if (!terminal && failure is null) failure = "The T0 event stream ended before the turn completed.";
            if (index is { } outputIndex)
            {
                var visible = AgentWireMetadata.VisibleText(answer.ToString(), key, final: true);
                if (visible.Length > visibleLength) yield return wire.TextDelta(outputIndex, visible[visibleLength..]);
                foreach (var part in wire.EndText(outputIndex, visible)) yield return part;
            }
            foreach (var part in wire.Tool(Receipt(ReceiptPrefix + Guid.NewGuid().ToString("N")))) yield return part;
            var metadata = new { session_id = session, turn_id = turn, model, sequence = cursor, status, usage = usage.ValueKind == JsonValueKind.Object ? (JsonElement?)NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(usage), key) : null };
            var accounting = Usage(usage);
            if (failure is not null) yield return wire.Failed(metadata, failure, accounting);
            else if (status is "turn.interrupted" or "turn.cancelled" or "interrupted" or "cancelled" or "canceled")
                yield return wire.Incomplete(wire.Result("incomplete", metadata, accounting));
            else yield return wire.Finished(metadata, accounting);
        }
        finally
        {
            if (!terminal && deadline.IsCancellationRequested)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await SendAsync(client, key, path + "/interrupt", new { }, cleanup.Token, read: false); }
                catch (Exception ex) when (ex is HttpRequestException or ProviderRequestException or IOException or OperationCanceledException) { }
            }
        }

        ResponseMcpCallItem Receipt(string id) => AgentWireMetadata.Activity(Id, id, SessionTool,
            Element(new { session_id = session, model, turn_id = turn, sequence = cursor, receipt = receipts.Write(new(id, model!, session, cursor)) }));
    }

    private static T0Session? ReadSession(ResponseRequest request, IT0SessionReceipts protection)
    {
        foreach (var item in (request.Input?.Items ?? []).Reverse())
        {
            if (item is not ResponseMcpCallItem { Id: { } id, ServerLabel: Id, Name: SessionTool } receipt || !id.StartsWith(ReceiptPrefix, StringComparison.Ordinal)) continue;
            if (receipt.Status != "completed" || receipt.Output is not { } output || String(output, "receipt") is not { } token) throw InvalidReceipt();
            var session = protection.Read(token);
            if (session.Item != id || String(output, "session_id") != session.Session) throw InvalidReceipt();
            return session;
        }
        return null;
    }

    private static async Task<HttpResponseMessage?> OpenAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try { return await NativeHttp.SendAsync(client, request, ct, ErrorText); }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested && (ex.StatusCode is null || (int)ex.StatusCode >= 500)) { return null; }
    }

    private static async ValueTask<bool> NextAsync<T>(IAsyncEnumerator<T> frames, CancellationToken ct)
    {
        try { return await frames.MoveNextAsync(); }
        catch (IOException) when (!ct.IsCancellationRequested) { return false; }
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, string key, string path, object body, CancellationToken ct, bool read = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: Json) };
        request.Headers.Authorization = new("Bearer", key);
        using var response = await NativeHttp.SendAsync(client, request, ct, ErrorText);
        return read ? await NativeHttp.ReadAsync<JsonElement>(response, Json, ct) : default;
    }

    private static string? ErrorText(JsonElement value) => String(Property(value, "error"), "code") switch
    {
        "quota_exceeded" => "T0 account quota is exhausted (quota_exceeded).",
        "rate_limited" => "T0 rate limit reached (rate_limited).",
        "session_not_ready" => "The T0 session is busy (session_not_ready).",
        "session_expired" => "The T0 session expired (session_expired).",
        _ => null
    };

    private static ResponseUsage? Usage(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return null;
        var input = Count("tokens_in");
        var output = Count("tokens_out");
        return new() { InputTokens = input, OutputTokens = output,
            TotalTokens = input is { } i && output is { } o && (long)i + o <= int.MaxValue ? i + o : null,
            InputTokensDetails = new() { CachedTokens = Count("cache_read"), CacheWriteTokens = Count("cache_write") } };
        int? Count(string key) => Number(data, key) is >= 0 and <= int.MaxValue and var n ? (int)n : null;
    }

    private static long? Number(JsonElement data, string key) => Property(data, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var n) && n >= 0 ? n : null;
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static ProviderRequestException InvalidReceipt() => new("Invalid or unavailable T0 session receipt.", 403);
    private static bool Identifier(string? id) => id is { Length: > 0 and <= 200 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static string UpstreamId(JsonElement data, string key) => String(data, key) is { } id && Identifier(id) ? id : throw new JsonException($"T0 returned an invalid {key}.");
}
