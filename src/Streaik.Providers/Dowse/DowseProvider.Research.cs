using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Dowse;

internal sealed partial class DowseProvider
{
    private static async IAsyncEnumerable<ResponseStreamPart> ResearchAsync(HttpClient client, Dictionary<string, JsonElement> body,
        string key, string[] urls, bool streaming, AgentResponses wire, [EnumeratorCancellation] CancellationToken ct)
    {
        var auth = NativeHttp.Bearer(key);
        using var request = NativeHttp.Post("research", body, auth, NoHeaders, Json, "text/event-stream, application/json");
        using var started = await NativeHttp.SendAsync(client, request, ct, ErrorMessage);
        var events = new List<ResearchEvent>();
        string? runId = null;
        var terminal = false;
        HttpResponseMessage? resumed = null;
        Outcome? outcome = null;
        try
        {
            if (started.StatusCode == HttpStatusCode.Accepted && started.Content.Headers.ContentType?.MediaType != "text/event-stream")
            {
                var run = await NativeHttp.ReadAsync<JsonElement>(started, Json, ct);
                runId = ResearchId(run);
                var frame = new ResearchEvent("run", SafeObject(run, key, urls));
                if (streaming) yield return wire.InProgress(new { run_id = runId, @event = frame.Event, raw = frame.Raw });
                events.Add(frame);
                // Never follow Location or issue a second POST; the run ID identifies the existing job.
                using var attach = new HttpRequestMessage(HttpMethod.Get, $"research/{runId}/events");
                auth(attach.Headers);
                attach.Headers.Accept.ParseAdd("text/event-stream");
                resumed = await NativeHttp.SendAsync(client, attach, ct, ErrorMessage);
            }

            long progressSize = 0;
            await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(resumed ?? started, ct))
            {
                if (data == "[DONE]") break;
                var value = JsonSerializer.Deserialize<JsonElement>(data, Json);
                if (eventName == "run") runId ??= ResearchId(value);
                var raw = eventName == "error" && value.ValueKind == JsonValueKind.String
                    ? NativeMediaOptions.SafeMediaResult(value, key, urls) : SafeObject(value, key, urls);
                if (eventName is "result" or "error")
                {
                    terminal = true;
                    outcome = ResearchResult(raw, runId, events, eventName == "error");
                    break;
                }
                if ((progressSize += data.Length) > 4 * 1024 * 1024 || events.Count >= 4096)
                    throw new IOException("Dowse Research progress exceeds the size limit.");
                events.Add(new(eventName, raw));
                if (streaming && eventName is "run" or "step" or "source")
                    yield return wire.InProgress(new { run_id = runId, @event = eventName, raw });
            }
        }
        finally
        {
            resumed?.Dispose();
            if (!terminal && runId is not null)
                await CancelResearchAsync(client, runId, key);
        }
        if (outcome is null) throw new IOException("Dowse Research ended without a result or error event.");
        foreach (var part in Finish(wire, outcome, streaming)) yield return part;
    }

    private sealed record ResearchEvent(string? Event, JsonElement Raw);

    private static string ResearchId(JsonElement run) => String(run, "id") is { Length: > 0 and <= 200 } id
        && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-') ? id
        : throw new JsonException("Dowse returned an invalid research run ID.");

    private static async Task CancelResearchAsync(HttpClient client, string runId, string key)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancel = new HttpRequestMessage(HttpMethod.Post, $"research/{runId}/cancel");
        NativeHttp.Bearer(key)(cancel.Headers);
        try { using var response = await client.SendAsync(cancel, HttpCompletionOption.ResponseHeadersRead, cleanup.Token); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { }
    }

    private static Outcome ResearchResult(JsonElement raw, string? runId, List<ResearchEvent> events, bool error)
    {
        var usage = Property(raw, "usage");
        var metadata = new { run_id = runId ?? String(raw, "id"), raw, events, usage = Optional(usage) };
        if (error || String(raw, "status") is "failed" or "cancelled")
            return new("", [], metadata, usage, raw.ValueKind == JsonValueKind.String ? raw.GetString()! : ErrorMessage(raw) ?? "Dowse Research failed.");

        var text = String(raw, "answer") ?? throw new JsonException("Dowse Research did not return an answer.");
        var annotations = new List<object>();
        foreach (var citation in Items(raw, "citations"))
        {
            var id = CreditCount(citation, "id");
            if (id is null || HttpUrl(String(citation, "url")) is null) continue;
            var marker = $"[{id.Value.ToString(CultureInfo.InvariantCulture)}]";
            var offset = 0;
            var found = false;
            while (text.IndexOf(marker, offset, StringComparison.Ordinal) is var start && start >= 0)
            {
                offset = start + marker.Length;
                annotations.Add(Annotation(citation, start, offset)!);
                found = true;
            }
            if (!found) annotations.Add(Annotation(citation, 0, text.Length)!);
        }
        return new(text, annotations.ToArray(), metadata, usage);
    }
}
