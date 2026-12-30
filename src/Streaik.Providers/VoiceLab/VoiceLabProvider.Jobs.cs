using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class VoiceLabProvider
{
    private const string Generations = "tts/generations/", Transcriptions = "stt/transcriptions/";
    private static string? ErrorCode(JsonElement raw) => String(Property(raw, "error"), "code");
    private static string JobId(string? id, string prefix) => Segment(id) && id!.StartsWith(prefix, StringComparison.Ordinal)
        ? id : throw new JsonException("Invalid VoiceLab job identifier.");
    private static bool NewSubmission(HttpResponseMessage response) => !response.Headers.Contains("Idempotent-Replayed");
    private static double Delay(HttpResponseMessage response) => Math.Clamp(response.Headers.RetryAfter?.Delta?.TotalSeconds ?? 1, 1, 10);

    private async Task<HttpResponseMessage> SubmitAsync(HttpClient client, string path, HttpContent content,
        IReadOnlyDictionary<string, string> headers, bool stream, bool rewindable, CancellationToken ct)
    {
        var key = headers.GetValueOrDefault("Idempotency-Key") ?? Guid.NewGuid().ToString("D");
        if (path == Stt ? !Guid.TryParseExact(key, "D", out _) : key.Length is < 8 or > 128 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw new ProviderRequestException("Invalid VoiceLab idempotency key.");
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
            request.Headers.Authorization = new("Bearer", Key);
            request.Headers.Add("Idempotency-Key", key);
            request.Headers.Accept.ParseAdd(stream ? "text/event-stream" : path == Stt ? "application/json" : "audio/wav");
            try { return await NativeHttp.SendAsync(client, request, ct, errorCode: ErrorCode); }
            catch (UpstreamHttpException ex) when (rewindable && attempt < 2 && ex.StatusCode == HttpStatusCode.Conflict
                && ex.NativeCode is "idempotency_in_progress" or "request_in_progress")
            {
                await Task.Delay(TimeSpan.FromSeconds(int.TryParse(ex.RetryAfter, out var s) ? Math.Clamp(s, 1, 10) : 5), clock ?? TimeProvider.System, ct);
            }
            finally { request.Content = null; } // Caller owns the same rewindable bytes for all attempts.
        }
    }

    private async Task<JsonElement> PollAsync(HttpClient client, string path, string id, double delay, CancellationToken ct)
    {
        // Derive the documented same-origin status path from a validated ID. Never authorize a response-supplied URL.
        return await MediaJobs.PollAsync(default, state => state.ValueKind == JsonValueKind.Undefined ? delay : String(state, "status") switch
        {
            "queued" or "processing" or "running" => delay,
            "completed" => null,
            "failed" => throw new UpstreamHttpException(HttpStatusCode.BadGateway, "VoiceLab job failed.") { NativeCode = ErrorCode(state) },
            _ => throw new JsonException("Unexpected VoiceLab job status.")
        }, async (_, token) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path + id);
            request.Headers.Authorization = new("Bearer", Key);
            using var poll = await NativeHttp.SendAsync(client, request, token, errorCode: ErrorCode);
            delay = poll.Headers.RetryAfter is null ? Math.Min(delay * 1.5, 5) : Delay(poll);
            var raw = await NativeHttp.ReadAsync<JsonElement>(poll, Json, token);
            if (String(raw, "id") != id) throw new JsonException("Mismatched VoiceLab job.");
            return raw;
        }, clock ?? TimeProvider.System, ct);
    }

    private async Task DeleteAsync(HttpClient client, string path, string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var message = new HttpRequestMessage(HttpMethod.Delete, path + id);
        message.Headers.Authorization = new("Bearer", Key);
        try { using var response = await client.SendAsync(message, timeout.Token); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { /* Best effort only. */ }
    }

    private JsonElement SafeJob(JsonElement job)
    {
        var safe = JsonObject.Create(job)!;
        safe.Remove("audio_url");
        safe.Remove("audio_url_expires_at");
        return NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(safe), Key);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != Stt) throw new ProviderRequestException("Select VoiceLab file STT.", 422);
        var fields = MediaJobs.FileOptions(Id, audio, options, "include_speakers", "dedupe");
        using var form = new MultipartFormDataContent();
        AddFile(form, "audio", audio, mediaType, fileName);
        form.Add(new StringContent(language ?? NativeMediaOptions.StringOption(fields, "language") ?? "auto"), "language");
        foreach (var name in new[] { "include_speakers", "dedupe" })
            if (fields.TryGetValue(name, out var value))
            {
                if (!bool.TryParse(value.ToString(), out var enabled)) throw new ProviderRequestException($"Invalid {name}.");
                form.Add(new StringContent(enabled ? "true" : "false"), name);
            }
        using var client = clients.CreateClient(Id);
        using var response = await SubmitAsync(client, Stt, form, headers, false, audio.CanSeek, ct);
        var initial = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var id = JobId(String(initial, "id"), "stt_");
        var accepted = response.StatusCode == HttpStatusCode.Accepted;
        var created = accepted && NewSubmission(response) && String(initial, "status") is "queued" or "processing";
        if (String(initial, "status") == "failed") throw new UpstreamHttpException(HttpStatusCode.BadGateway, "VoiceLab transcription failed.") { NativeCode = ErrorCode(initial) };
        // An accepted replay can be completed but never includes its transcript. A 200 is a dedupe hit.
        var job = accepted ? await PollAsync(client, Transcriptions, id, Delay(response), ct) : initial;
        if (String(job, "status") != "completed") throw new JsonException("Incomplete VoiceLab transcription.");
        try { return Transcript(model, SafeJob(job)); }
        finally { if (created) await DeleteAsync(client, Transcriptions, id); }
    }

    private static TranscriptionResponse Transcript(string model, JsonElement raw)
    {
        var text = String(raw, "transcript") ?? throw new JsonException("Missing VoiceLab transcript.");
        var duration = HttpFileTranscription.Number(raw, "duration_ms") / 1000;
        var language = String(raw, "language");
        var segments = Array(Property(raw, "segments")).Select(s => (timing: Timing(s), speaker: String(s, "speaker"), source: s)).ToArray();
        var words = segments.SelectMany(s => Array(Property(s.source, "words")).Select(w => (timing: Timing(w), s.speaker))).ToArray();
        var body = JsonSerializer.SerializeToElement(new { text, language, duration, speakers = Array(Property(raw, "speakers")).ToArray(),
            segments = segments.Select((s, id) => new { id, s.speaker, text = s.timing.Text, start = s.timing.StartSecond, end = s.timing.EndSecond }),
            words = words.Select(w => new { w.speaker, word = w.timing.Text, start = w.timing.StartSecond, end = w.timing.EndSecond }) }, Json);
        return new() { Text = text, Language = language, DurationInSeconds = duration, Segments = segments.Select(x => x.timing).ToArray(),
            Words = words.Select(x => x.timing).ToArray(), ProviderMetadata = new() { [Id] = raw },
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = body } };

        static TranscriptionSegment Timing(JsonElement value)
        {
            if (HttpFileTranscription.Number(value, "start_ms") is not double start || HttpFileTranscription.Number(value, "end_ms") is not double end
                || start < 0 || end < start || String(value, "text") is not { } item) throw new JsonException("Invalid VoiceLab timing.");
            return new() { Text = item, StartSecond = start / 1000, EndSecond = end / 1000 };
        }
    }
}
