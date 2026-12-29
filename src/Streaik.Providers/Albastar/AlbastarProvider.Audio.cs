using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AlbastarProvider
{
    private static readonly HashSet<string> AudioFields = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };

    private Dictionary<string, string> AudioHeaders(HttpResponseMessage response) => HttpSpeechAudio.Headers(response, ApiKey(),
        "x-job-id", "x-trace-id", "x-queue-timeout", "x-duration-s", "server-timing", "x-request-id");

    // Both audio routes may have already created a job when the HTTP hold ends. Never POST twice.
    private async Task<HttpResponseMessage> AudioAsync(string path, HttpContent content, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        request.Headers.Authorization = new("Bearer", ApiKey());
        NativeHttp.ApplyHeaders(request, headers);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                await response.Content.LoadIntoBufferAsync(64 * 1024, ct);
                var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
                if (ErrorCode(body) == "queued")
                {
                    var id = String(body, "job_id") ?? String(Property(body, "error"), "job_id") ?? AudioHeaders(response).GetValueOrDefault("x-job-id");
                    if (NativeVideoMedia.ValidId(id) && id!.StartsWith("mj_", StringComparison.Ordinal))
                    {
                        response.Headers.Remove("x-job-id");
                        response.Headers.Add("x-job-id", id);
                        return response;
                    }
                }
            }
            await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct, errorCode: ErrorCode);
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, AudioFields);
        if (!string.IsNullOrEmpty(language)) NativeMediaOptions.Set(fields, "language", language);
        fields.TryAdd("response_format", JsonSerializer.SerializeToElement("verbose_json"));
        var timings = new List<string>();
        foreach (var name in new[] { "timestamp_granularities[]", "timestamp_granularities", "timestampGranularities" })
            if (fields.Remove(name, out var value) && timings.Count == 0)
            {
                if (value.ValueKind == JsonValueKind.String) timings.Add(value.GetString()!);
                else timings.AddRange(Array(value).Select(v => v.GetString()!));
            }
        using var form = HttpSpeechMedia.SdkForm(model, audio, mediaType, fileName, fields);
        foreach (var timing in timings) form.Add(new StringContent(timing), "timestamp_granularities[]");
        using var response = await AudioAsync("audio/transcriptions", form, headers, ct);
        var captured = AudioHeaders(response);
        JsonElement raw;
        InferenceJob.Snapshot? job = null;
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            job = await WaitAsync(Media, null, captured["x-job-id"], headers, ct);
            raw = Result(job.Body);
        }
        else if (response.Content.Headers.ContentType?.MediaType == "text/plain")
            raw = JsonSerializer.SerializeToElement(new { text = await response.Content.ReadAsStringAsync(ct) });
        else raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        raw = NativeMediaOptions.SafeResult(raw, ApiKey());
        var words = HttpFileTranscription.Timings(raw, "words", "word").ToArray();
        var seconds = job is null ? "duration" : "duration_s";
        return new()
        {
            Text = String(raw, "text") ?? throw new JsonException("Missing Albastar transcript."), Language = String(raw, "language"),
            DurationInSeconds = HttpFileTranscription.Number(raw, seconds), Usage = UsageCounts(raw, seconds),
            Segments = HttpFileTranscription.Timings(raw, "segments", "text"), Words = words.Length == 0 ? null : words,
            ProviderMetadata = job is null ? HttpFileTranscription.Metadata(Id, raw, captured) : JobMetadata(job),
            Response = new() { ModelId = model, Headers = captured, Timestamp = DateTime.UtcNow, Body = raw }
        };
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Invalid Albastar speech model or input.");
        var body = HttpSpeechMedia.SpeechPayload(Id, request);
        if (Music(request.Model))
        {
            body["prompt"] = request.Input;
            foreach (var field in new[] { "input", "voice", "speed", "instructions", "language" }) body.Remove(field);
            if (body.Remove("response_format", out var format)) body["format"] ??= format;
            return await JobAudioAsync(await WaitAsync(Songs, body, null, headers, ct), true, ct);
        }

        var model = request.Model.Split('/')[0];
        body["model"] = model;
        if (request.Model.StartsWith("kokoro/", StringComparison.Ordinal)) body["voice"] = request.Model[7..];
        var voice = body["voice"]?.GetValue<string>();
        if (voice is not null && (model != "kokoro" || !NativeVideoMedia.ValidId(voice) || voice.StartsWith("up_", StringComparison.OrdinalIgnoreCase) || voice.StartsWith("vo_", StringComparison.OrdinalIgnoreCase))
            || body.ContainsKey("reference_text") || body.ContainsKey("params"))
            throw new ProviderRequestException("Albastar reference voices are disabled.", 422);

        // The OpenAI speech endpoint requires a voice and accepts no job-only parameters.
        if (voice is null || body.Any(p => p.Key is not ("model" or "input" or "voice" or "instructions" or "response_format" or "speed")))
        {
            body.Remove("model");
            body.Remove("input");
            body["text"] = request.Input;
            if (body.Remove("instructions", out var instructions)) body["instruct"] ??= instructions;
            if (body.Remove("response_format", out var format)) body["format"] ??= format;
            var payload = Job("speech", model, body, out _);
            return await JobAudioAsync(await WaitAsync(Media, payload, null, headers, ct), false, ct);
        }

        using var response = await AudioAsync("audio/speech", JsonContent.Create(body, options: Json), headers, ct);
        var captured = AudioHeaders(response);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            return await JobAudioAsync(await WaitAsync(Media, null, captured["x-job-id"], headers, ct), false, ct);
        JsonElement? usage = double.TryParse(captured.GetValueOrDefault("x-duration-s"), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration)
            && duration >= 0 && double.IsFinite(duration) ? JsonSerializer.SerializeToElement(new { duration_s = duration }) : null;
        return HttpSpeechMedia.BinarySpeech(response, captured, NativeMediaOptions.Metadata(Id, new { headers = captured }), usage);
    }

    private async Task<HttpResponseMessage> JobAudioAsync(InferenceJob.Snapshot job, bool music, CancellationToken ct)
    {
        var item = Result(job.Body);
        var url = String(item, "url") ?? throw new JsonException("Missing Albastar audio URL.");
        var usage = UsageCounts(item, "duration_s");
        if (music)
        {
            // Authenticate only the fixed file route for this generation, never a response-supplied host.
            var format = String(item, "format");
            var path = $"{Songs}/{JobId(job.Body, Songs)}/files/audio.{format}";
            if (format is not ("wav" or "mp3") || url != "https://api.albastov.com/v1/" + path)
                throw new JsonException("Unexpected Albastar music file URL.");
            using var client = CreateClient();
            using var file = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", ApiKey(), NoHeaders, ct, ErrorCode);
            return HttpSpeechMedia.BinarySpeech(file, AudioHeaders(file), JobMetadata(job), usage);
        }
        using var delivery = CreateClient(Assets);
        var fallback = String(item, "content_type") ?? "audio/mpeg";
        if (!fallback.StartsWith("audio/", StringComparison.Ordinal) || url.Contains(ApiKey(), StringComparison.Ordinal))
            throw new JsonException("Invalid Albastar speech result.");
        var (data, mime) = await PublicMediaDelivery.DownloadBytesAsync(delivery, url, fallback, InlineLimit, ct);
        var content = new ByteArrayContent(data.Array!, data.Offset, data.Count);
        content.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(content, JobMetadata(job)) { Usage = usage, ResponseHeaders = job.Headers };
    }
}
