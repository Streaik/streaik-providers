using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SarvamProvider : IStreamingSpeechEventsProvider, ISpeechProvider, ITranscriptionProvider
{
    private const string Jobs = "speech-to-text/job/v1";
    private const int AudioLimit = 32 * 1024 * 1024;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = PlanSpeech(request.Model, request.Input, request.Voice, null, request.ResponseFormat, request.Speed, null,
            NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls));
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, "text-to-speech", plan.Payload, Auth(key), headers, Json, ct);
        var audio = Array(Property(raw, "audios")).FirstOrDefault();
        if (audio.ValueKind != JsonValueKind.String || audio.GetString() is not { Length: > 0 } data || data.Length > AudioLimit * 4L / 3 + 4)
            throw new JsonException("Sarvam returned invalid audio.");
        var content = new ByteArrayContent(Convert.FromBase64String(data));
        content.Headers.ContentType = new(plan.Mime);
        var metadata = raw.EnumerateObject().Where(property => property.Name != "audios").ToDictionary(property => property.Name, property => property.Value);
        var safe = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(metadata, Json), key);
        var safeHeaders = NativeHttp.SafeResponseMetadataHeaderValues(responseHeaders);
        var response = new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, safe))
        {
            RequestBody = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(plan.Payload, Json), key),
            ResponseBody = safe, ResponseHeaders = safeHeaders
        };
        foreach (var (name, value) in safeHeaders) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechCoreAsync(PlanSpeech(request.Model, request.Input, request.Voice, null, request.ResponseFormat, request.Speed, null,
            NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls)), request.Model, request.Instructions, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is not { Type: "text", Text: not null }))
            throw new ProviderRequestException("Sarvam streaming speech requires text.");
        var text = string.Concat(request.Text.Select(part => part.Text));
        SpeechPlan? plan = null;
        foreach (var part in request.Text.Where(part => part.Text.Length > 0))
        {
            var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls);
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, Controls)) options[name] = value;
            var current = PlanSpeech(request.Model, text, part.Voice ?? request.Voice, request.Language,
                request.OutputFormat?.Type, request.Speed, request.OutputFormat?.Rate, options);
            if (plan is not null && !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(plan.Payload, Json), JsonSerializer.SerializeToElement(current.Payload, Json)))
                throw new ProviderRequestException("Sarvam requires the same voice and options for all text parts.");
            plan = current;
        }
        return StreamSpeechCoreAsync(plan ?? throw new ProviderRequestException("Sarvam requires text."), request.Model, request.Instructions,
            request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechCoreAsync(SpeechPlan plan, string model, string? instructions, bool raw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "text-to-speech/stream") { Content = JsonContent.Create(plan.Payload, options: Json) };
        Auth(ApiKey())(request.Headers);
        NativeHttp.ApplyHeaders(request, headers);
        request.Headers.Accept.ParseAdd(plan.Mime);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream") mime = plan.Mime;
        if (!mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) && mime != "application/octet-stream")
            throw new JsonException("Sarvam returned a non-audio stream.");
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(response);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[16 * 1024];
        var length = await stream.ReadAsync(buffer, ct);
        if (length == 0) throw new IOException("Sarvam returned empty audio.");
        yield return new SpeechStreamStartPart { Warnings = string.IsNullOrWhiteSpace(instructions) ? [] : [new { type = "unsupported", feature = "instructions" }] };
        yield return new SpeechResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow, Headers = responseHeaders };
        for (; length > 0; length = await stream.ReadAsync(buffer, ct))
        {
            var encoded = Convert.ToBase64String(buffer, 0, length);
            if (raw) yield return new SpeechRawPart { RawValue = encoded };
            yield return new SpeechAudioPart { Audio = encoded, AudioFormat = new() { Type = mime, Rate = plan.Rate } };
        }
        yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, new { headers = responseHeaders }) };
    }

    private static SpeechPlan PlanSpeech(string model, string text, string? voice, string? language, string? format, double? speed, double? rate,
        Dictionary<string, JsonElement> payload)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Sarvam requires speech input text.");
        var codec = (format ?? Option(payload, "output_audio_codec") ?? "wav").ToLowerInvariant() switch
        {
            "audio/wav" => "wav", "audio/mpeg" or "audio/mp3" => "mp3", "audio/opus" or "audio/ogg" or "ogg" => "opus",
            "audio/flac" => "flac", "audio/aac" => "aac", "audio/basic" or "audio/mulaw" or "ulaw" => "mulaw",
            "audio/alaw" => "alaw", "audio/pcm" or "pcm" or "pcm16" or "pcm_s16le" => "linear16",
            var value => value
        };
        var mime = codec switch
        {
            "wav" => "audio/wav", "mp3" => "audio/mpeg", "opus" => "audio/opus", "flac" => "audio/flac", "aac" => "audio/aac",
            "mulaw" => "audio/mulaw", "alaw" => "audio/alaw", "linear16" => "audio/pcm", _ => "application/octet-stream"
        };
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "text", text);
        var languageOption = Option(payload, "language"); // The gateway maps the Vercel batch speech field here.
        payload.Remove("language");
        NativeMediaOptions.Set(payload, "language_code", language ?? languageOption ?? Option(payload, "language_code") ?? "en-IN");
        NativeMediaOptions.Set(payload, "output_audio_codec", codec);
        if (voice is not null) NativeMediaOptions.Set(payload, "speaker", voice);
        if (speed is not null && !payload.ContainsKey("pace")) NativeMediaOptions.Set(payload, "pace", speed);
        if (rate is { } sampleRate)
        {
            if (!double.IsFinite(sampleRate) || sampleRate <= 0 || sampleRate != Math.Truncate(sampleRate) || sampleRate > int.MaxValue)
                throw new ProviderRequestException("Sarvam sample rate must be a positive integer.");
            NativeMediaOptions.Set(payload, "speech_sample_rate", (int)sampleRate);
        }
        if (codec == "opus" && !payload.ContainsKey("speech_sample_rate"))
            NativeMediaOptions.Set(payload, "speech_sample_rate", 24000);
        var actualRate = payload.GetValueOrDefault("speech_sample_rate");
        return new(payload, mime, actualRate.ValueKind == JsonValueKind.Number && actualRate.TryGetInt32(out var n) ? n : null);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var payload = NativeMediaOptions.Read(Id, options, Controls);
        language = string.IsNullOrWhiteSpace(language) ? Option(payload, "language") : language;
        payload.Remove("language");
        var codec = Option(payload, "input_audio_codec");
        var extension = codec?.Replace("pcm_", "", StringComparison.OrdinalIgnoreCase) ?? mediaType.Split(';')[0].ToLowerInvariant() switch
        {
            "audio/mpeg" or "audio/mp3" => "mp3", "audio/m4a" or "audio/mp4" or "audio/x-m4a" => "m4a",
            "audio/flac" or "audio/x-flac" => "flac", "audio/ogg" or "audio/opus" => "ogg", "audio/webm" => "webm", _ => "wav"
        };
        if (extension.Length is 0 or > 24 || !extension.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new ProviderRequestException("Invalid Sarvam input audio codec.");
        var filename = "audio." + extension;
        var bytes = Convert.FromBase64String(await BoundedBase64Async(audio, AudioLimit, ct));
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "language_code", language ?? Option(payload, "language_code") ?? "unknown");
        payload.TryAdd("mode", JsonSerializer.SerializeToElement("transcribe"));
        payload.TryAdd("with_timestamps", JsonSerializer.SerializeToElement(true));
        payload.TryAdd("with_diarization", JsonSerializer.SerializeToElement(false));

        var key = ApiKey();
        using var client = CreateClient();
        using var storage = CreateClient(Storage);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        try
        {
            var started = await JobAsync(HttpMethod.Post, Jobs, new { job_parameters = payload });
            var id = String(started, "job_id");
            if (string.IsNullOrEmpty(id) || id.Length > 128 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new JsonException("Sarvam returned an invalid job ID.");
            var upload = await JobAsync(HttpMethod.Post, Jobs + "/upload-files", new { job_id = id, files = new[] { filename } });
            var uploadUri = StorageUri(upload, "upload_urls", filename);
            using (var put = new HttpRequestMessage(HttpMethod.Put, uploadUri) { Content = new ByteArrayContent(bytes) })
            {
                if (MediaTypeHeaderValue.TryParse(mediaType, out var type)) put.Content.Headers.ContentType = type;
                if (uploadUri.IdnHost.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase)) put.Headers.Add("x-ms-blob-type", "BlockBlob");
                using var sent = await storage.SendAsync(put, HttpCompletionOption.ResponseHeadersRead, token);
                if (!sent.IsSuccessStatusCode) throw new IOException("Sarvam could not upload audio to storage.");
            }
            _ = await JobAsync(HttpMethod.Post, $"{Jobs}/{id}/start", null, readBody: false);
            JsonElement status;
            while (true)
            {
                status = await JobAsync(HttpMethod.Get, $"{Jobs}/{id}/status", null);
                var state = String(status, "job_state")?.ToLowerInvariant();
                if (state is "completed" or "partiallycompleted") break;
                if (state is null or "failed" or "cancelled" or "canceled") throw new IOException("Sarvam transcription did not complete.");
                await Task.Delay(250, token);
            }
            var filenames = Array(Property(status, "job_details")).SelectMany(row => Array(Property(row, "outputs")))
                .Select(row => String(row, "file_name")).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (filenames.Length is 0 or > 64) throw new JsonException("Sarvam returned an unexpected transcription output list.");
            var download = await JobAsync(HttpMethod.Post, Jobs + "/download-files", new { job_id = id, files = filenames });
            var results = new List<JsonElement>();
            foreach (var name in filenames)
            {
                var url = StorageUri(download, "download_urls", name);
                using var get = new HttpRequestMessage(HttpMethod.Get, url);
                using var result = await storage.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, token);
                if (!result.IsSuccessStatusCode) throw new IOException("Sarvam could not retrieve a transcription result.");
                await using var body = await result.Content.ReadAsStreamAsync(token);
                var raw = JsonSerializer.Deserialize<JsonElement>(Convert.FromBase64String(await BoundedBase64Async(body, 4 * 1024 * 1024, token)), Json);
                results.Add(NativeMediaOptions.SafeResult(raw, key, url.AbsoluteUri));
            }
            var metadata = JsonSerializer.SerializeToElement(new { job_id = id, job_state = String(status, "job_state"), results }, Json);
            var segments = results.SelectMany(Segments).ToList();
            return new() { Text = string.Join('\n', results.Select(result => String(result, "transcript") ?? throw new JsonException("Sarvam returned no transcript."))),
                Language = results.Select(row => String(row, "language_code")).FirstOrDefault(value => value is not null) ?? language,
                Segments = segments, DurationInSeconds = segments.Count > 0 ? segments.Max(segment => segment.EndSecond) : null,
                ProviderMetadata = NativeMediaOptions.Metadata(Id, metadata), Response = new() { ModelId = model, Timestamp = now, Body = metadata } };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ProviderRequestException("Sarvam transcription timed out.", 504); }

        async Task<JsonElement> JobAsync(HttpMethod method, string path, object? body, bool readBody = true)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body, options: Json) };
            Auth(key)(request.Headers);
            NativeHttp.ApplyHeaders(request, headers);
            using var response = await NativeHttp.SendAsync(client, request, token);
            return readBody ? await NativeHttp.ReadAsync<JsonElement>(response, Json, token) : default;
        }
    }

    private static Uri StorageUri(JsonElement body, string collection, string name)
    {
        var entries = Property(body, collection);
        var entry = Property(entries, name);
        if (entry.ValueKind == JsonValueKind.Undefined && entries.ValueKind == JsonValueKind.Object && entries.EnumerateObject().Count() == 1)
            entry = entries.EnumerateObject().Single().Value;
        return PublicMediaDelivery.RequirePublicHttpsUri(String(entry, "file_url"));
    }

    private static IEnumerable<TranscriptionSegment> Segments(JsonElement row)
    {
        var timestamps = Property(row, "timestamps");
        var words = Array(Property(timestamps, "words"));
        var starts = Array(Property(timestamps, "start_time_seconds"));
        var ends = Array(Property(timestamps, "end_time_seconds"));
        foreach (var (word, start, end) in words.Zip(starts, ends))
            if (word.ValueKind == JsonValueKind.String && start.ValueKind == JsonValueKind.Number && end.ValueKind == JsonValueKind.Number
                && start.TryGetSingle(out var from) && end.TryGetSingle(out var to) && float.IsFinite(from) && float.IsFinite(to) && from >= 0 && to >= from)
                yield return new() { Text = word.GetString()!, StartSecond = from, EndSecond = to };
    }

    private static string? Option(Dictionary<string, JsonElement> options, string name)
        => options.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private sealed record SpeechPlan(Dictionary<string, JsonElement> Payload, string Mime, int? Rate);
}
