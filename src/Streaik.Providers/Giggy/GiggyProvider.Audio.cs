using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class GiggyProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "input", "text", "voice", "response_format", "stream", "stream_format", "instructions", "speed", "sample_rate" };
    private static readonly HashSet<string> SttControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "audio", "file", "stream", "response_format", "source_audio_data_url", "microphone" };

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeechAsync(AudioSpeechRequest request, bool stream,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown Giggy speech model.");
        var characters = request.Input.EnumerateRunes().Count();
        if (string.IsNullOrWhiteSpace(request.Input) || characters > 20000 || !string.IsNullOrEmpty(request.Instructions))
            throw new ProviderRequestException("Giggy speech requires up to 20,000 characters and does not accept instructions.", 422);
        var fields = Read(Id, request.AdditionalProperties, SpeechControls);
        var voice = ModelVoice(request.Model) ?? Uuid(StringOption(fields, "voice_id") ?? request.Voice);
        if (voice is null) throw new ProviderRequestException("Giggy speech requires a voice UUID.", 422);
        Set(fields, "voice_id", voice);
        Set(fields, "text", request.Input);
        if (request.Speed is { } speed)
        {
            var settings = fields.GetValueOrDefault("voice_settings");
            if (settings.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
                throw new ProviderRequestException("Giggy voice_settings must be an object.");
            var native = settings.ValueKind == JsonValueKind.Object ? System.Text.Json.Nodes.JsonObject.Create(settings)! : new();
            native["speed"] ??= speed;
            Set(fields, "voice_settings", native);
        }

        var rateFields = Read(Id, request.AdditionalProperties, NoFields);
        var sampleRate = Count(JsonSerializer.SerializeToElement(rateFields), "sample_rate") ?? 24000;
        var fallback = (request.ResponseFormat?.ToLowerInvariant(), sampleRate) switch
        {
            (null or "", _) => null,
            ("mp3" or "audio/mpeg" or "mp3_24000_160", _) => "mp3_24000_160",
            ("pcm" or "pcm16" or "audio/pcm", 8000 or 16000 or 24000) => $"pcm_{sampleRate}",
            ("pcm_8000" or "pcm_16000" or "pcm_24000" or "ulaw_8000" or "alaw_8000", _) => request.ResponseFormat,
            ("mulaw" or "audio/basic", _) => "ulaw_8000",
            ("alaw" or "audio/x-alaw-basic", _) => "alaw_8000",
            _ => throw new ProviderRequestException("Unsupported Giggy audio format or sample rate.", 422)
        };
        var format = StringOption(fields, "output_format") ?? fallback;
        var mode = StringOption(fields, "mode") ?? (stream || format is not (null or "mp3_24000_160") ? "streaming" : "fast");
        format ??= mode == "streaming" ? "pcm_24000" : "mp3_24000_160";
        var (mime, audioFormat, actualRate) = (mode, format) switch
        {
            ("batch" or "fast", "mp3_24000_160") when !stream => ("audio/mpeg", "mp3", 24000),
            ("streaming", "pcm_24000") => ("audio/pcm", "pcm", 24000),
            ("streaming", "pcm_16000") => ("audio/pcm", "pcm", 16000),
            ("streaming", "pcm_8000") => ("audio/pcm", "pcm", 8000),
            ("streaming", "ulaw_8000") => ("audio/basic", "mulaw", 8000),
            ("streaming", "alaw_8000") => ("audio/x-alaw-basic", "alaw", 8000),
            _ => throw new ProviderRequestException("Giggy streaming requires PCM or G.711; Batch and Fast require MP3.", 422)
        };
        Set(fields, "mode", mode);
        Set(fields, "output_format", format);
        if (fields.Remove("privacy", out var privacy)) fields.Add("privacy", privacy);

        var key = Key();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        using var client = clients.CreateClient(Id);
        using var upstream = new HttpRequestMessage(HttpMethod.Post, "text-to-speech") { Content = JsonContent.Create(fields, options: Json) };
        NativeHttp.ApplyHeaders(upstream, headers);
        if (mode == "streaming") { upstream.Headers.Remove("Idempotency-Key"); upstream.Headers.Remove("Prefer"); }
        else if (!upstream.Headers.Contains("Idempotency-Key")) upstream.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));

        try
        {
            using var response = await SendAsync(client, upstream, key, null, token, HttpStatusCode.SeeOther);
            var requestId = Uuid(Header(response, "request-id"));
            var count = HeaderCount(response, "character-cost") is <= 20000 and var reportedCharacters ? reportedCharacters : characters;
            var credits = (long?)null;
            HttpContent audio;
            if (mode == "streaming" && response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == mime)
            {
                audio = response.Content;
                response.Content = new ByteArrayContent([]); // The caller owns the upstream content and its stream.
            }
            else if (mode != "streaming" && response.StatusCode is HttpStatusCode.SeeOther or HttpStatusCode.Accepted)
            {
                var location = response.Headers.Location?.OriginalString;
                if (response.StatusCode == HttpStatusCode.Accepted)
                {
                    var result = await WaitAsync(client, response, key, token);
                    location = ResultUrl(result);
                    requestId = String(result, "generation_uuid") ?? requestId;
                    credits = Count(result, "credits_deducted");
                }
                using var delivery = clients.CreateClient(Assets);
                var (bytes, _) = await PublicMediaDelivery.DownloadBytesAsync(delivery, location ?? "", mime, 25 * 1024 * 1024, token);
                audio = new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count);
            }
            else throw new JsonException("Giggy returned an unexpected speech response.");

            audio.Headers.ContentType = new(mime);
            var language = StringOption(fields, "language_code")?.Split('-')[0].ToLowerInvariant();
            var cost = mode switch
            {
                "batch" => credits ?? Math.Max(25, 3 * ((count + 49) / 50)),
                "fast" => credits ?? Math.Max(25, 4 * ((count + 49) / 50)),
                _ => (long?)null // REST Streaming has language-dependent pricing; audio delivery alone does not establish settlement.
            };
            var metadata = Metadata(Id, new { generation_uuid = requestId, mode, input_characters = count, credits_deducted = credits,
                audioFormat, sampleRate = actualRate, language, warning = Header(response, "X-Giggy-Warning-Code") });
            AddEstimate(metadata, cost);
            var resultResponse = new SpeechProviderResponse(audio, metadata) { ResponseHeaders = SafeSpeechHeaders(response, requestId, count) };
            return resultResponse;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        { throw new ProviderRequestException("Timed out waiting for Giggy speech; the generation may still complete.", 504); }
    }

    private static Dictionary<string, string> SafeSpeechHeaders(HttpResponseMessage response, string? requestId, long characters)
    {
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        if (requestId is not null) headers["request-id"] = requestId;
        headers["character-cost"] = characters.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var name in new[] { "x-trace-id", "X-Giggy-Warning-Code", "X-Giggy-Warning", "RateLimit-Limit", "RateLimit-Remaining", "RateLimit-Reset" })
            if (Header(response, name) is { } value) headers[name] = value;
        return headers;
    }

    internal async Task<HttpResponseMessage> TranscribeCompatibilityAsync(string model, IFormCollection input, IFormFile file,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Giggy transcription model.");
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", file);
        form.Add(new StringContent(model), "model");
        foreach (var (name, value) in input)
        {
            if (name is "model" or "stream") continue;
            foreach (var item in value)
                if (item is not null) form.Add(new StringContent(item), name == "timestamp_granularities" ? "timestamp_granularities[]" : name);
        }
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, "audio/transcriptions") { Content = form };
        return await SendAsync(client, request, Key(), headers, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Giggy transcription model.");
        var fields = Read(Id, options, SttControls);
        if (!string.IsNullOrWhiteSpace(language)) fields.TryAdd("language", JsonSerializer.SerializeToElement(language));
        var mode = StringOption(fields, "mode") ?? (True(fields.GetValueOrDefault("timestamps")) ? "batch" : "fast");
        if (mode is not ("batch" or "fast")) throw new ProviderRequestException("Giggy HTTP file transcription supports Batch and Fast in this route.", 422);
        Set(fields, "mode", mode);
        var source = StringOption(fields, "source_url");
        fields.Remove("source_url");
        fields.Remove("privacy", out var privacy);
        if (privacy.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
            throw new ProviderRequestException("Giggy privacy must be an object.");

        var key = Key();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, "audio/transcriptions");
        if (source is not null)
        {
            if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
                throw new ProviderRequestException("Giggy source_url must be a public HTTPS URL.");
            Set(fields, "source_url", source);
            if (privacy.ValueKind == JsonValueKind.Object) fields.Add("privacy", privacy);
            request.Content = JsonContent.Create(fields, options: Json);
        }
        else
        {
            if (privacy.ValueKind == JsonValueKind.Object)
                foreach (var property in privacy.EnumerateObject()) fields.TryAdd(property.Name, property.Value);
            var query = string.Join('&', fields.Where(pair => pair.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                .Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value.ValueKind == JsonValueKind.String ? pair.Value.GetString()! : pair.Value.GetRawText())));
            request.RequestUri = new Uri("audio/transcriptions?" + query, UriKind.Relative);
            var file = new StreamContent(audio);
            file.Headers.ContentType = new(AudioMime(mediaType, fileName));
            request.Content = file;
        }
        try
        {
            using var admission = await SendAsync(client, request, key, headers, token);
            if (admission.StatusCode != HttpStatusCode.Accepted) throw new JsonException("Giggy did not admit the recording as a job.");
            var result = await WaitAsync(client, admission, key, token);
            using var delivery = clients.CreateClient(Assets);
            var (bytes, _) = await PublicMediaDelivery.DownloadBytesAsync(delivery, ResultUrl(result), "application/json", 25 * 1024 * 1024, token);
            using var document = JsonDocument.Parse(bytes.AsMemory());
            var raw = document.RootElement;
            var text = String(raw, "text") ?? throw new JsonException("Giggy returned no transcript field.");
            var milliseconds = Count(raw, "audio_duration_ms") ?? throw new JsonException("Giggy returned no audio duration.");
            var languages = Array(Property(raw, "languages")).Where(item => item.ValueKind == JsonValueKind.String).Take(2).ToArray();
            var segments = Array(Property(raw, "words")).Select(word => new TranscriptionSegment
            { Text = String(word, "text") ?? "", StartSecond = (Count(word, "start_ms") ?? 0) / 1000d, EndSecond = (Count(word, "end_ms") ?? 0) / 1000d }).ToArray();
            var credits = Property(result, "credit_refund_issued").ValueKind == JsonValueKind.True ? null : Count(result, "credits_deducted");
            var safe = SafeResult(raw, key);
            var metadata = Metadata(Id, new { generation_uuid = String(result, "generation_uuid"), mode, audio_duration_ms = milliseconds, credits_deducted = credits, transcript = safe });
            AddEstimate(metadata, credits ?? decimal.Ceiling(milliseconds * (mode == "batch" ? 2000m : 2100m) / 3600000m));
            return new() { Text = text, DurationInSeconds = milliseconds / 1000d, Language = languages is [var detected] ? detected.GetString() : null,
                Segments = segments, ProviderMetadata = metadata,
                Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = safe, Headers = NativeHttp.SafeResponseMetadataHeaders(admission) } };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        { throw new ProviderRequestException("Timed out waiting for the Giggy transcription; the generation may still complete.", 504); }
    }

    private static bool True(JsonElement value) => value.ValueKind == JsonValueKind.True
        || value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var parsed) && parsed;

    private static string AudioMime(string mediaType, string fileName)
        => (MediaTypeHeaderValue.TryParse(mediaType, out var parsed) ? parsed.MediaType?.ToLowerInvariant() : null) switch
        {
            "audio/wav" or "audio/x-wav" or "audio/wave" => "audio/wav", "audio/mpeg" or "audio/mp3" => "audio/mpeg",
            "audio/mp4" or "audio/x-m4a" or "video/mp4" => "audio/mp4", "audio/flac" or "audio/x-flac" => "audio/flac",
            "audio/ogg" or "audio/opus" or "application/ogg" => "audio/ogg", "audio/webm" or "video/webm" => "audio/webm",
            "audio/aac" or "audio/aacp" => "audio/aac",
            _ => Path.GetExtension(fileName).ToLowerInvariant() switch
            {
                ".wav" => "audio/wav", ".mp3" => "audio/mpeg", ".m4a" or ".mp4" => "audio/mp4", ".flac" => "audio/flac",
                ".ogg" or ".opus" => "audio/ogg", ".webm" => "audio/webm", ".aac" => "audio/aac",
                _ => throw new ProviderRequestException("Unsupported Giggy upload format.", 415)
            }
        };

    // Giggy's reference USD prices use the Studio/Scale conversion, not the caller's effective plan rate.
    private static void AddEstimate(Dictionary<string, JsonElement> metadata, decimal? credits)
    {
        if (credits is { } count) metadata["gateway"] = JsonSerializer.SerializeToElement(new { cost = count / 100000m });
    }
}
