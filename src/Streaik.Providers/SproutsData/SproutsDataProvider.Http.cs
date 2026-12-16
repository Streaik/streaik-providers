using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.SproutsData;

internal sealed partial class SproutsDataProvider
{
    private const string AmbiguousStart = "SproutsData may have started a run. List runs before starting again; starting is not idempotent.";

    private static async Task<JsonElement> StartAsync(HttpClient client, string key, Dictionary<string, JsonElement> body, CancellationToken ct)
    {
        using var request = NativeHttp.Post(RunsPath, body, headers => headers.Add("X-API-Key", key), new Dictionary<string, string>(), Json, "application/json");
        try
        {
            using var response = await SendAsync(client, request, key, ct, start: true);
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (!ValidRunId(String(raw, "run_id"))) throw new JsonException("Missing SproutsData run ID.");
            return Safe(raw, key);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && (TransportFailure(e) || e is JsonException))
        {
            throw new UpstreamHttpException(HttpStatusCode.BadGateway, AmbiguousStart, new(false, "ambiguous_start"));
        }
    }

    private static async Task<JsonElement> ReadRunAsync(HttpClient client, string key, string runId, CancellationToken ct, bool cancel = false)
    {
        var path = $"{RunsPath}/{Uri.EscapeDataString(runId)}" + (cancel ? "/cancel" : "");
        var result = await ReadAsync(client, key, path, ct, cancel ? HttpMethod.Post : HttpMethod.Get);
        if (String(result, "run_id") != runId) throw new JsonException("SproutsData returned a different run ID.");
        return result;
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, string key, string path, CancellationToken ct, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        request.Headers.Add("X-API-Key", key);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendAsync(client, request, key, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a SproutsData response object.");
        return Safe(raw, key);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, string key, CancellationToken ct, bool start = false)
    {
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            var status = response.StatusCode;
            var message = await ProviderErrorText.ReadAsync(response, ct, raw =>
            {
                var code = String(Property(raw, "error"), "code") ?? String(Property(raw, "detail"), "code") ?? String(raw, "code");
                var details = ProviderErrorText.FromJson(raw);
                return (code, details) switch
                {
                    (null, null) => null, (null, _) => details, (_, null) => code, _ => $"{code}: {details}"
                };
            });
            var diagnostic = ProviderErrorText.Sanitize(message, [key]);
            if (start && (int)status >= 500 && status != HttpStatusCode.ServiceUnavailable)
                throw new UpstreamHttpException(status, diagnostic is null ? AmbiguousStart : $"{AmbiguousStart} {diagnostic}", new(false, "ambiguous_start"));

            var retry = response.Headers.RetryAfter;
            var wait = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
            var hint = status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                ? new UpstreamRetryHint(true, "sproutsdata_unavailable", wait is { } delay ? Math.Max(0L, (long)Math.Ceiling(delay.TotalMilliseconds)) : null)
                : null;
            throw new UpstreamHttpException(status, diagnostic ?? $"SproutsData returned HTTP {(int)status}.", hint);
        }
    }

    private sealed record Frame(string Event, string? Id, JsonElement Data);

    private static async IAsyncEnumerable<Frame> FollowEventsAsync(HttpClient client, string key, Run run, [EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(1);
            var reconnect = run.IsActive;
            // Scope the previous connection so it is disposed before reconnecting.
            await using (var frames = ReadEventsAsync(client, key, run.Path + "/events", run.EventId, ct).GetAsyncEnumerator())
            {
                while (true)
                {
                    try { if (!await frames.MoveNextAsync()) break; }
                    catch (UpstreamHttpException e) when (e.Retry is { ShouldRetry: true } hint)
                    { delay = RetryDelay(hint, delay); reconnect = true; break; }
                    catch (Exception e) when (TransportFailure(e)) { break; }

                    var frame = frames.Current;
                    if (frame.Id is { } id)
                    {
                        if (id == run.EventId) continue;
                        run.EventId = id;
                    }
                    yield return frame;
                    if (frame.Event == "error") run.Error = ProviderErrorText.FromJson(frame.Data)
                        ?? String(frame.Data, "error") ?? String(frame.Data, "code") ?? "SproutsData ended the event stream with an error.";
                    if (frame.Event is "run.done" or "error") yield break;
                }
            }
            if (!reconnect || !await WaitAsync(delay, ct)) yield break;
        }
    }

    private static async IAsyncEnumerable<Frame> ReadEventsAsync(HttpClient client, string key, string path, string? eventId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-API-Key", key);
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (eventId is not null) request.Headers.Add("Last-Event-ID", eventId);
        using var response = await SendAsync(client, request, key, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException("Expected a SproutsData event stream.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await foreach (var item in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (item.Data.Length > 16 * 1024 * 1024) throw new JsonException("SproutsData event exceeds the size limit.");
            yield return new(item.EventType, item.EventId is { } id && ValidEventId(id) ? id : null,
                Safe(JsonSerializer.Deserialize<JsonElement>(item.Data, Json), key));
        }
    }

    private static async Task<JsonElement?> FollowReadAsync(Func<CancellationToken, Task<JsonElement>> read, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delay = PollInterval;
            try { return await read(ct); }
            catch (UpstreamHttpException e) when (e.Retry is { ShouldRetry: true } hint) { delay = RetryDelay(hint, delay); }
            catch (Exception e) when (TransportFailure(e)) { }
            if (!await WaitAsync(delay, ct)) break;
        }
        return null;
    }

    private static bool TransportFailure(Exception error) => error is IOException or HttpRequestException { StatusCode: null } or OperationCanceledException;

    private static TimeSpan RetryDelay(UpstreamRetryHint hint, TimeSpan minimum) => hint.DelayMilliseconds is { } ms
        ? TimeSpan.FromMilliseconds(Math.Clamp(ms, (long)minimum.TotalMilliseconds, 30 * 60 * 1000L)) : minimum;

    private static async Task<bool> WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); return true; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
    }
}
