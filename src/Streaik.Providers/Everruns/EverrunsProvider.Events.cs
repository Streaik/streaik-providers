using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class EverrunsProvider
{
    private readonly record struct Output(string Type, JsonElement Data = default, JsonElement Snapshot = default);

    private static async IAsyncEnumerable<Output> ReadTurnAsync(HttpClient client, string key, string path, Run run,
        [EnumeratorCancellation] CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct);
                await foreach (var evt in BackfillAsync(client, key, path, run.Sequence, ct))
                {
                    if (run.Accept(evt) is not { } output) continue;
                    yield return output;
                    if (Terminal(output.Type)) yield break;
                }
            }
            var query = run.Event is { } cursor ? "since_id=" + Escape(cursor) : "after_sequence=" + run.Sequence.ToString(CultureInfo.InvariantCulture);
            using var request = Request(HttpMethod.Get, path + "/sse?" + query, key);
            request.Headers.Accept.ParseAdd("text/event-stream");
            using var response = await OpenAsync(client, request, ct);
            if (response is null) continue;
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using var frames = NativeHttp.ReadSseFramesAsync(response, read.Token, dispatchTrailingFrame: false).GetAsyncEnumerator(read.Token);
            Task<bool>? move = null;
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
                var tick = timer.WaitForNextTickAsync(ct).AsTask();
                move = NextAsync(frames, read.Token);
                while (true)
                {
                    var poll = await Task.WhenAny(move, tick) == tick;
                    ct.ThrowIfCancellationRequested();
                    if (poll) tick = timer.WaitForNextTickAsync(ct).AsTask();
                    else
                    {
                        if (!await move) { move = null; break; }
                        move = null;
                        var frame = frames.Current;
                        if (frame.Event == "disconnecting" || frame.Data == "[DONE]") break;
                        if (frame.Event is not ("connected" or "heartbeat") && !string.IsNullOrWhiteSpace(frame.Data))
                        {
                            var evt = JsonSerializer.Deserialize<JsonElement>(frame.Data);
                            if (run.Accept(evt, frame.Id) is { } output)
                            {
                                yield return output;
                                if (Terminal(output.Type)) yield break;
                                poll = output.Type is "tool.call_requested" or "tool.approval_requested" or "session.status_changed" or "turn.waiting_for_input";
                            }
                        }
                        move = NextAsync(frames, read.Token);
                    }

                    if (poll && run.Turn is not null)
                    {
                        var session = await GetAsync(client, key, path, ct);
                        if (String(session, "id") != run.Session) throw new JsonException("Everruns returned a different session.");
                        if (Paused(session))
                        {
                            yield return new("paused", Snapshot: session);
                            yield break;
                        }
                    }
                }
            }
            finally
            {
                // A poll can find a pending action while a frame read is still outstanding.
                await read.CancelAsync();
                if (move is not null)
                {
                    try { await move; }
                    catch (OperationCanceledException) when (read.IsCancellationRequested) { }
                    catch (IOException) { }
                }
            }
        }
    }

    private static bool Terminal(string type) => type is "turn.completed" or "turn.failed" or "turn.cancelled" or "turn.sealed";

    private static async IAsyncEnumerable<JsonElement> BackfillAsync(HttpClient client, string key, string path, long sequence,
        [EnumeratorCancellation] CancellationToken ct)
    {
        for (var pages = 0; pages < 100; pages++)
        {
            var page = await GetAsync(client, key, path + "/events?after_sequence=" + sequence.ToString(CultureInfo.InvariantCulture) + "&limit=100", ct);
            var rows = Property(page, "data");
            if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Everruns returned an invalid events page.");
            var last = sequence;
            foreach (var evt in rows.EnumerateArray())
            {
                last = Math.Max(last, Number(evt, "sequence") ?? last);
                yield return evt;
            }
            if (!Flag(page, "has_more")) yield break;
            var next = Number(page, "next_sequence") ?? last;
            if (next <= sequence) throw new JsonException("Everruns returned a non-advancing event cursor.");
            sequence = next;
        }
        throw new JsonException("Everruns event replay exceeded the page limit.");
    }

    private static async Task VerifyPauseAsync(HttpClient client, string key, string path, Run run, CancellationToken ct)
    {
        await foreach (var evt in BackfillAsync(client, key, path, run.Sequence, ct))
        {
            var type = String(evt, "type");
            var data = Property(evt, "data");
            var turn = String(Property(evt, "context"), "turn_id") ?? String(data, "turn_id");
            if (type == "turn.started" && turn != run.Turn || type is not null && Terminal(type) && turn == run.Turn)
                throw StaleAction();
        }
    }

    private static async Task<HttpResponseMessage?> OpenAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try { return await NativeHttp.SendAsync(client, request, ct); }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested && (ex.StatusCode is null || (int)ex.StatusCode >= 500)) { return null; }
    }

    private static async Task<bool> NextAsync<T>(IAsyncEnumerator<T> frames, CancellationToken ct)
    {
        try { return await frames.MoveNextAsync(); }
        catch (IOException) when (!ct.IsCancellationRequested) { return false; }
    }

    private sealed class Run(string session)
    {
        internal string Session => session;
        internal string? Turn { get; set; }
        internal string? Message { get; set; }
        internal long Sequence { get; set; }
        internal string? Event { get; set; }
        internal ResponseUsage? Usage { get; private set; }
        private readonly HashSet<string> eventIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TextOutput> texts = new(StringComparer.Ordinal);

        internal object Metadata(string status) => new { session_id = session, turn_id = Turn, input_message_id = Message, status };

        internal Output? Accept(JsonElement evt, string? frameId = null)
        {
            if (String(evt, "type") is not { } type || String(evt, "session_id") != session) return null;
            var eventId = String(evt, "id") ?? frameId;
            if (Number(evt, "sequence") is { } seq && seq <= Sequence) return null;
            if (eventId is not null && (eventId == Event || !eventIds.Add(eventId))) return null;
            if (Number(evt, "sequence") is { } next) Sequence = next;
            if (eventId is not null && Identifier(eventId)) Event = eventId;

            var context = Property(evt, "context");
            var data = Property(evt, "data");
            var turn = String(context, "turn_id") ?? String(data, "turn_id");
            var input = String(context, "input_message_id") ?? String(data, "input_message_id");
            if (input is null && type is "input.message" or "input.message.received")
                input = String(Property(data, "message"), "id") ?? String(data, "message_id");
            if (Turn is null && Identifier(turn) && input is not null && input == Message) Turn = turn;
            if (Turn is null || turn != Turn) return null;
            if (Terminal(type) && Property(data, "usage") is { ValueKind: JsonValueKind.Object } usage)
            {
                var cached = Number(usage, "cache_read_tokens");
                var written = Number(usage, "cache_creation_tokens");
                var prompt = Number(usage, "input_tokens") is { } uncached && uncached <= int.MaxValue && cached is null or <= int.MaxValue && written is null or <= int.MaxValue
                    ? uncached + (cached ?? 0) + (written ?? 0) : (long?)null;
                var completion = Number(usage, "output_tokens");
                Usage = new() { InputTokens = Count(prompt), OutputTokens = Count(completion),
                    TotalTokens = Count(prompt is { } i && completion is >= 0 and <= int.MaxValue and var o ? i + o : null),
                    InputTokensDetails = new() { CachedTokens = Count(cached), CacheWriteTokens = Count(written) } };
            }
            return new(type, data);
        }

        internal IEnumerable<ResponseStreamPart> Project(Output output, AgentResponses wire, Channel channel, string key)
        {
            var data = output.Data;
            if (output.Type == "conversation.message")
            {
                var messageId = String(data, "message_id");
                if (channel.Explicit && String(data, "text") is { Length: > 0 } text)
                    foreach (var part in wire.Text(Redact(text, key))) yield return part;
                var files = Array(Property(data, "files")).Where(f => f.ValueKind == JsonValueKind.String).Select(f => Redact(f.GetString()!, key)).ToArray();
                if (files.Length != 0)
                    foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"everruns-files-{Guid.NewGuid():N}", "everruns_files", Element(new { message_id = messageId, files })))) yield return part;
                yield break;
            }
            if (channel.Explicit) yield break; // The generated assistant message is private in explicit mode.
            if (output.Type == "output.message.delta" && String(data, "message_id") is { } id && String(data, "delta") is { Length: > 0 } delta)
            {
                var buffer = Text(id);
                if (buffer.Done) yield break;
                buffer.Native.Append(delta);
                foreach (var part in Update(buffer, wire, AgentWireMetadata.VisibleText(buffer.Native.ToString(), key))) yield return part;
            }
            else if (output.Type == "output.message.completed")
            {
                var msg = Property(data, "message");
                if (String(msg, "role") is not (null or "assistant")) yield break;
                var msgId = String(msg, "id") ?? String(data, "message_id");
                if (msgId is null) yield break;
                var text = string.Concat(Array(Property(msg, "content")).Where(part => String(part, "type") == "text").Select(part => String(part, "text")));
                if (text.Length == 0 && !texts.ContainsKey(msgId)) yield break;
                var buffer = Text(msgId);
                if (buffer.Done) yield break;
                foreach (var part in Update(buffer, wire, Redact(text.Length > 0 ? text : buffer.Native.ToString(), key))) yield return part;
                foreach (var part in Close(buffer, wire)) yield return part;
            }
        }

        internal IEnumerable<ResponseStreamPart> CloseText(AgentResponses wire, string key)
        {
            foreach (var item in texts.Values.Where(item => !item.Done))
            {
                foreach (var part in Update(item, wire, AgentWireMetadata.VisibleText(item.Native.ToString(), key, final: true))) yield return part;
                foreach (var part in Close(item, wire)) yield return part;
            }
        }

        private TextOutput Text(string id)
        {
            if (!texts.TryGetValue(id, out var buffer)) texts.Add(id, buffer = new("msg_everruns_" + Guid.NewGuid().ToString("N")));
            return buffer;
        }

        private static IEnumerable<ResponseStreamPart> Update(TextOutput buffer, AgentResponses wire, string value)
        {
            if (value.Length == 0) yield break;
            if (buffer.Index is null)
            {
                buffer.Index = wire.NextIndex;
                foreach (var part in wire.StartText(buffer.Id)) yield return part;
            }
            if (value.StartsWith(buffer.Visible, StringComparison.Ordinal) && value.Length > buffer.Visible.Length)
                yield return wire.TextDelta(buffer.Index.Value, value[buffer.Visible.Length..], buffer.Id);
            buffer.Visible = value;
        }

        private static IEnumerable<ResponseStreamPart> Close(TextOutput buffer, AgentResponses wire)
        {
            if (buffer.Done || buffer.Index is not { } index) yield break;
            buffer.Done = true;
            foreach (var part in wire.EndText(index, buffer.Visible, itemId: buffer.Id)) yield return part;
        }

        private static int? Count(long? value) => value is >= 0 and <= int.MaxValue ? (int)value.Value : null;
        private sealed record TextOutput(string Id)
        {
            internal StringBuilder Native { get; } = new();
            internal string Visible { get; set; } = "";
            internal int? Index { get; set; }
            internal bool Done { get; set; }
        }
    }
}
