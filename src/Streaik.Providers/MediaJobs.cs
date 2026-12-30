using System.Net;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class MediaJobs
{
    // Only poll an existing job. Creation requests must never be retried implicitly.
    internal static async Task<JsonElement> PollAsync(JsonElement state, Func<JsonElement, double?> nextDelay,
        Func<JsonElement, CancellationToken, Task<JsonElement>> poll, TimeProvider clock, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        double remaining = 300;
        double? backoff = null;
        try
        {
            for (var attempt = 0; attempt <= 150; attempt++)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if ((backoff ?? nextDelay(state)) is not { } seconds) return state;
                if (!double.IsFinite(seconds) || seconds < 0) throw new JsonException("Invalid media job delay.");
                seconds = Math.Max(1, seconds);
                if (attempt == 150 || seconds >= remaining) break;
                remaining -= seconds;
                await Task.Delay(TimeSpan.FromSeconds(seconds), clock, timeout.Token);
                backoff = null;
                try { state = await poll(state, timeout.Token); }
                catch (UpstreamHttpException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests
                    && int.TryParse(ex.RetryAfter, out var retry) && retry > 0) { backoff = retry; }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested) { }
        throw new UpstreamHttpException(HttpStatusCode.GatewayTimeout, "Media job timed out.");
    }

    internal static Dictionary<string, JsonElement> Options(string id, IReadOnlyDictionary<string, JsonElement>? options,
        params string[] names)
    {
        var fields = NativeMediaOptions.Read(id, options, new HashSet<string>(), legacyMetadata: true);
        return fields.Where(pair => names.Contains(pair.Key)).ToDictionary();
    }

    internal static Dictionary<string, JsonElement> FileOptions(string id, Stream audio, IReadOnlyDictionary<string, JsonElement>? options,
        params string[] names)
    {
        var fields = Options(id, options, ["language", "url", "audio_url", "source_url", "file_url", .. names]);
        if (audio.CanSeek && audio.Length == audio.Position || fields.Keys.Any(k => k is "url" or "audio_url" or "source_url" or "file_url"))
            throw new ProviderRequestException("Transcription requires a nonempty file, not a URL.");
        return fields;
    }

    internal static SpeechProviderResponse Speech(string id, ArraySegment<byte> bytes, string mime, JsonElement metadata, JsonElement? usage,
        Dictionary<string, string>? responseHeaders = null)
    {
        if (bytes.Count == 0) throw new JsonException("Missing speech audio.");
        var content = new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count);
        content.Headers.ContentType = new(mime);
        return new(content, NativeMediaOptions.Metadata(id, metadata)) { ResponseBody = metadata, Usage = usage, ResponseHeaders = responseHeaders };
    }

    internal static TranscriptionResponse Transcript(string id, JsonElement data, JsonElement metadata, JsonElement? usage,
        bool subtitles = false)
    {
        var segments = Property(data, "segments");
        if (subtitles && segments.ValueKind != JsonValueKind.Array) throw new JsonException("Missing subtitle segments.");
        var timed = Array(segments).Select(Timed).ToArray();
        var text = subtitles ? string.Join(" ", timed.Select(s => s.Text))
            : String(data, "text") ?? String(data, "transcript") ?? throw new JsonException("Missing transcript.");
        var words = Property(data, "words") is { ValueKind: JsonValueKind.Array } list ? Array(list).ToArray()
            : Array(segments).SelectMany(s => Array(Property(s, "words"))).ToArray();
        var body = ToObject(data);
        body["text"] = text;
        if (words.Length > 0 && !body.ContainsKey("words")) body["words"] = JsonSerializer.SerializeToNode(words);
        if (usage.HasValue) body["usage"] = Copy(usage.Value);
        return new()
        {
            Text = text, Language = String(data, "language"), DurationInSeconds = Seconds(data, "duration") ?? Seconds(data, "duration_seconds"),
            Segments = timed, Words = words.Length == 0 ? null : words.Select(Timed).ToArray(), Usage = usage,
            ProviderMetadata = NativeMediaOptions.Metadata(id, metadata),
            Response = new() { Timestamp = DateTime.UtcNow, Body = JsonSerializer.SerializeToElement(body) }
        };
    }

    private static double? Seconds(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } n
        && n.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds >= 0 ? seconds : null;

    private static TranscriptionSegment Timed(JsonElement item)
    {
        if (Seconds(item, "start") is not { } start || Seconds(item, "end") is not { } end || end < start)
            throw new JsonException("Invalid transcript timing.");
        return new() { StartSecond = start, EndSecond = end,
            Text = String(item, "text") ?? String(item, "punctuated_word") ?? String(item, "word") ?? throw new JsonException("Missing timed text.") };
    }
}
