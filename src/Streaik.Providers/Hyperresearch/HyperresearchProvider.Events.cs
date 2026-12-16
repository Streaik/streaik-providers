using System.Globalization;
using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Hyperresearch;

internal sealed partial class HyperresearchProvider
{
    private static readonly TimeSpan DefaultReconnect = TimeSpan.FromSeconds(2);
    private sealed class EventConnection(TimeSpan retry)
    {
        internal TimeSpan Retry { get; set; } = retry;
        internal TimeSpan? RetryAfter { get; set; }
    }

    private sealed class TemporaryReadException(HttpStatusCode status, TimeSpan? retryAfter)
        : HttpRequestException($"Hyperresearch status read returned HTTP {(int)status}.", null, status)
    {
        internal TimeSpan? RetryAfter { get; } = retryAfter;
    }

    private static async IAsyncEnumerable<ResponseStreamPart> WatchAsync(HttpClient client, string key, Run run, AgentResponses wire, bool replaySettled,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var retry = DefaultReconnect;
        var nextPoll = DateTimeOffset.UtcNow + PollInterval;
        var statusNotBefore = DateTimeOffset.MinValue;
        while ((run.IsActive || replaySettled) && !ct.IsCancellationRequested)
        {
            var connection = new EventConnection(retry);
            using var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (replaySettled) readCancellation.CancelAfter(TimeSpan.FromSeconds(5));
            await using var events = ReadEventsAsync(client, key, run, connection, readCancellation.Token).GetAsyncEnumerator();
            Task<bool>? read = null;
            Task? poll = null;
            try
            {
                while ((run.IsActive || replaySettled) && !readCancellation.IsCancellationRequested)
                {
                    read ??= AdvanceAsync(events, ct);
                    var untilPoll = nextPoll - DateTimeOffset.UtcNow;
                    if (!replaySettled && (untilPoll <= TimeSpan.Zero || !read.IsCompleted
                        && await Task.WhenAny(read, poll ??= Task.Delay(untilPoll, readCancellation.Token)) != read))
                    {
                        if (ct.IsCancellationRequested) break;
                        await RefreshSnapshotAsync();
                        poll = null;
                        yield return wire.InProgress(run.Metadata());
                        continue;
                    }
                    if (!await read) break;
                    read = null;
                    var frame = events.Current;
                    var eventId = frame.EventId is { } id && ValidCursor(id) ? id : null;
                    if (eventId is not null && AlreadyDelivered(eventId, run.Cursor)) continue;
                    JsonElement payload;
                    try { payload = JsonSerializer.Deserialize<JsonElement>(frame.Data); }
                    catch (JsonException) { continue; }
                    run.Cursor = eventId ?? run.Cursor; // Connection-level errors never change the replay position.
                    var data = Safe(payload, key);
                    yield return wire.InProgress(run.Metadata(nativeEvent: new { type = frame.EventType, id = eventId, data }));
                    var terminalError = frame.EventType == "error" && Property(data, "terminal").ValueKind == JsonValueKind.True;
                    if (terminalError) run.TerminalError = String(data, "message");
                    if (terminalError || frame.EventType == "done")
                    {
                        break; // Confirm the outcome from the run snapshot, not from an SSE event alone.
                    }
                }
            }
            finally
            {
                await readCancellation.CancelAsync();
                if (read is not null) await read;
            }
            if (replaySettled || !run.IsActive || ct.IsCancellationRequested) break;

            var now = DateTimeOffset.UtcNow;
            if (now >= nextPoll || now >= statusNotBefore && connection.RetryAfter is null)
            {
                await RefreshSnapshotAsync();
                yield return wire.InProgress(run.Metadata());
            }
            if (!run.IsActive) break;
            retry = connection.Retry;
            var delay = connection.RetryAfter is { } after && after > retry ? after : retry;
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }

        async Task RefreshSnapshotAsync()
        {
            var delay = await RefreshAsync(client, key, run, ct);
            nextPoll = DateTimeOffset.UtcNow + (delay ?? PollInterval);
            statusNotBefore = delay is null ? DateTimeOffset.MinValue : nextPoll;
        }
    }

    private static async Task<bool> AdvanceAsync(IAsyncEnumerator<SseItem<string>> events, CancellationToken ct)
    {
        try { return await events.MoveNextAsync(); }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is IOException || ex is HttpRequestException { StatusCode: null }))
        { return false; } // A lost connection is replayed from the last delivered event ID.
    }

    private static async IAsyncEnumerable<SseItem<string>> ReadEventsAsync(HttpClient client, string key, Run run, EventConnection connection,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{RunsPath}/{run.Id}/events");
        request.Headers.Authorization = new("Bearer", key);
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (run.Cursor is { } cursor) request.Headers.Add("Last-Event-ID", cursor);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        connection.RetryAfter = RetryAfter(response);
        if (Transient(response.StatusCode)) yield break;
        await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct, ErrorText);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new JsonException("Hyperresearch did not return an SSE stream.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var parser = SseParser.Create(stream);
        try
        {
            await foreach (var frame in parser.EnumerateAsync(ct))
            {
                UpdateRetry();
                if (frame.Data.Length > 2 * 1024 * 1024) throw new JsonException("Hyperresearch event exceeds the size limit.");
                yield return frame;
            }
        }
        finally
        {
            // SseParser also observes retry-only frames, which don't produce a data event.
            UpdateRetry();
        }

        void UpdateRetry()
        {
            if (parser.ReconnectionInterval >= TimeSpan.Zero)
                connection.Retry = TimeSpan.FromMilliseconds(Math.Clamp(parser.ReconnectionInterval.TotalMilliseconds, 250, 30 * 60 * 1000));
        }
    }

    private static async Task<TimeSpan?> RefreshAsync(HttpClient client, string key, Run run, CancellationToken ct)
    {
        try { run.Snapshot = Safe(await GetRunAsync(client, key, run.Id, ct), key); }
        catch (TemporaryReadException ex) { return ex.RetryAfter is { } delay && delay > PollInterval ? delay : PollInterval; }
        catch (Exception ex) when (ex is IOException or OperationCanceledException || ex is HttpRequestException { StatusCode: null }) { }
        return null;
    }

    private static bool Transient(HttpStatusCode status) => status == HttpStatusCode.TooManyRequests || (int)status >= 500;
    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var delay = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow);
        return delay > TimeSpan.Zero ? (delay > TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(30) : delay) : null;
    }

    private static bool ValidCursor(string value) => value.Length is > 0 and <= 256 && value.All(c => c is >= '!' and <= '~');

    private static bool AlreadyDelivered(string id, string? cursor) => id == cursor
        || long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var next)
        && long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var previous) && next <= previous;
}
