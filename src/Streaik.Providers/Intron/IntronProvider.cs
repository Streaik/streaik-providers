using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class IntronRegistration
{
    public static IServiceCollection AddIntron(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, IntronProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://infer.voice.intron.io/");
            client.Timeout = TimeSpan.FromSeconds(150); // The synchronous endpoints can take 120 seconds to return a job ID.
        });
        PublicMediaDelivery.AddClient(services, IntronProvider.Assets);
        return services.AddProvider<IntronProvider>(IntronProvider.Id);
    }
}

internal sealed partial class IntronProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IStreamingSpeechProvider, ITranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "intron", Assets = "intron-assets";
    private const string VoicePrefix = "tts/voice/";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "voice", "language", "speed", "instructions", "response_format", "output_format", "stream", "stream_format" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio", "audio_file_blob", "language", "response_format", "stream", "timestamp_granularities", "timestamp_granularities[]" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        yield return Card("tts", "Intron Text to Speech", "speech", "Select a voice or supply the native language, accent, and gender.");
        yield return Card("stt", "Intron Transcription", "transcription", "Specify the input language. Synchronous uploads support up to 120 seconds of audio.");
        foreach (var (code, language) in TranscriptionLanguages)
            yield return Card($"stt/{code}", $"Intron Transcription — {language}", "transcription");
        foreach (var (code, language, accent, gender) in Voices())
            yield return Card($"{VoicePrefix}{code}/{accent}/{gender}", $"{language} — {accent} ({gender})", "speech", tags: ["voice"]);
    }

    private static Model Card(string id, string name, string type, string? description = null, string[]? tags = null)
        => new() { Id = id, Name = name, OwnedBy = "Intron", Type = type, Description = description, Tags = tags };

    public bool IsSpeechModel(string model) => model == "tts" || model.StartsWith(VoicePrefix, StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => model == "stt" || model.StartsWith("stt/", StringComparison.Ordinal);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select an Intron speech model.", 422);
        if (request.Input is not { } text || text.EnumerateRunes().Count() is < 2 or > 4096 || string.IsNullOrWhiteSpace(text))
            throw new ProviderRequestException("Intron speech requires 2–4096 characters.", 422);
        if (request.Speed is not null || !string.IsNullOrWhiteSpace(request.Instructions))
            throw new ProviderRequestException("Intron does not accept speech speed or instructions.", 422);

        var options = Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        var language = Field(options, "voice_language") ?? SpeechLanguage(request.AdditionalProperties);
        var accent = Field(options, "voice_accent");
        var gender = Field(options, "voice_gender");
        var voice = request.Model.StartsWith(VoicePrefix, StringComparison.Ordinal) ? request.Model[VoicePrefix.Length..] : request.Voice;
        if (voice is not null)
        {
            if (voice.StartsWith(VoicePrefix, StringComparison.Ordinal)) voice = voice[VoicePrefix.Length..];
            if (voice.Split('/') is [var code, var nativeAccent, var nativeGender])
                (language, accent, gender) = (code, nativeAccent, nativeGender);
            else if (voice is "male" or "female") gender ??= voice;
            else throw new ProviderRequestException("Select an Intron voice or use voice_language, voice_accent, and voice_gender.", 422);
        }
        if (!Segment(language) || !Segment(accent) || gender is not ("male" or "female"))
            throw new ProviderRequestException("Intron requires voice_language, voice_accent, and voice_gender.", 422);
        var format = (Field(options, "output_audio_format") ?? request.ResponseFormat ?? "wav").ToLowerInvariant() switch
        {
            "wav" or "audio/wav" => "wav",
            "opus" or "audio/opus" or "audio/ogg" => "opus",
            _ => throw new ProviderRequestException("Intron supports WAV and OPUS speech output.", 422)
        };
        Set(options, "text", text);
        Set(options, "voice_language", language);
        Set(options, "voice_accent", accent);
        Set(options, "voice_gender", gender);
        Set(options, "output_audio_format", format);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var submit = NativeHttp.Post("tts/v1/generate", options, NativeHttp.Bearer(key), headers, Json, "application/json");
        var result = await CompleteAsync(client, submit, key, speech: true, query: "", ct);
        var asset = String(Data(result.Final), "audio_path") ?? throw new JsonException("Intron did not return generated audio.");
        if (asset.Contains(key, StringComparison.Ordinal)) throw new IOException("Intron returned an unsafe audio URL.");
        using var delivery = clients.CreateClient(Assets);
        var fallback = format == "wav" ? "audio/wav" : "audio/ogg";
        var (encoded, mime) = await PublicMediaDelivery.DownloadAsync(delivery, asset, fallback, 32 * 1024 * 1024, ct);
        if (encoded.Length == 0 || mime != "application/octet-stream"
            && (format == "wav" ? mime is not ("audio/wav" or "audio/x-wav" or "audio/wave") : mime is not ("audio/ogg" or "audio/opus" or "application/ogg")))
            throw new IOException("Intron did not return the requested audio format.");
        var content = new ByteArrayContent(Convert.FromBase64String(encoded));
        content.Headers.ContentType = new(mime is "application/octet-stream" or "application/ogg" ? fallback : mime);
        var safe = SafeResult(result.Final, key, asset);
        var admission = result.Initial is { } initial ? (JsonElement?)SafeResult(initial, key, asset) : null;
        return new SpeechProviderResponse(content, Metadata(Id, new { audioFormat = format, voice_language = language, voice_accent = accent,
            voice_gender = gender, job = safe, admission, headers = result.Headers }))
        { ResponseHeaders = result.Headers, ResponseBody = safe };
    }

    // The gateway frames completed audio for SSE; generation still uses Intron's synchronous HTTP API.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select an Intron transcription model.", 422);
        var fields = Read(Id, options, TranscriptionControls, legacyMetadata: true);
        var code = model == "stt" ? Field(fields, "use_language_asr_input") ?? language ?? SpeechLanguage(options) : model[4..];
        if (!Segment(code)) throw new ProviderRequestException("Intron requires an input language code.", 422);
        Set(fields, "use_language_asr_input", code);
        var filename = Field(fields, "audio_file_name") ?? fileName;
        Set(fields, "audio_file_name", filename);
        var query = Field(fields, "get_structured_post_processing") is "t" or "true" or "TRUE" ? "?get_structured_post_processing=t" : "";
        fields.Remove("get_structured_post_processing");
        if (audio.CanSeek && audio.Length == audio.Position) throw new ProviderRequestException("Intron requires a nonempty audio file.", 422);
        using var form = new MultipartFormDataContent();
        AddFile(form, "audio_file_blob", audio, mediaType, fileName);
        foreach (var (name, value) in fields)
            if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var submit = new HttpRequestMessage(HttpMethod.Post, "file/v1/upload/sync") { Content = form };
        NativeHttp.Bearer(key)(submit.Headers);
        submit.Headers.Accept.ParseAdd("application/json");
        NativeHttp.ApplyHeaders(submit, headers);
        var result = await CompleteAsync(client, submit, key, speech: false, query, ct);
        var raw = SafeResult(result.Final, key);
        var data = Data(raw);
        var transcript = String(data, "audio_transcript") ?? String(data, "transcript_answer")
            ?? throw new JsonException("Intron did not return a transcript.");
        var metadata = HttpFileTranscription.Metadata(Id, raw, result.Headers);
        if (result.Initial is { } initial)
        {
            var combined = metadata[Id].EnumerateObject().ToDictionary(x => x.Name, x => x.Value);
            combined.TryAdd("admission", SafeResult(initial, key));
            metadata = Metadata(Id, combined);
        }
        return new() { Text = transcript, Segments = [], Language = String(data, "use_language_asr_input") ?? code,
            DurationInSeconds = HttpSpeechMedia.Number(data, "processed_audio_duration_in_seconds"), ProviderMetadata = metadata,
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw, Headers = result.Headers } };
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => HttpFileTranscription.StreamAsync(this, request, headers, ct);

    private sealed record JobResult(JsonElement Final, JsonElement? Initial, Dictionary<string, string> Headers);

    private static async Task<JobResult> CompleteAsync(HttpClient client, HttpRequestMessage submit, string key, bool speech, string query, CancellationToken ct)
    {
        var idField = speech ? "text_id" : "file_id";
        var prefix = speech ? "TTS_TEXT_AUDIO_" : "FILE_";
        var complete = prefix + (speech ? "GENERATED" : "TRANSCRIBED");
        var statusPath = speech ? "tts/v1/status/" : "file/v1/status/";
        var initial = await Send(submit, allowTimeout: true, ct);
        var id = JobId(initial.Body);
        if (!initial.Indeterminate && Status(initial.Body) == complete) return new(initial.Body, null, initial.Headers);
        if (!initial.Indeterminate && !Pending(Status(initial.Body))) throw Failure(initial.Body);
        if (!Segment(id)) throw new JsonException("Intron did not return a valid job ID for polling.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var retry = initial.Delay ?? TimeSpan.Zero;
        try
        {
            while (true)
            {
                await Task.Delay(retry, deadline.Token);
                using var poll = new HttpRequestMessage(HttpMethod.Get, statusPath + Uri.EscapeDataString(id!) + query);
                NativeHttp.Bearer(key)(poll.Headers);
                poll.Headers.Accept.ParseAdd("application/json");
                var latest = await Send(poll, allowTimeout: false, deadline.Token);
                retry = latest.Delay is { } delay && delay > TimeSpan.FromSeconds(1) ? delay : TimeSpan.FromSeconds(1);
                if (latest.Indeterminate) continue;
                if (JobId(latest.Body) is { } returned && returned != id) throw new JsonException("Intron returned a different job ID.");
                var status = Status(latest.Body);
                if (status == complete) return new(latest.Body, initial.Body, latest.Headers);
                if (!Pending(status)) throw Failure(latest.Body);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new ProviderRequestException("Intron did not finish processing before the polling deadline.", 504); }

        bool Pending(string? status) => status == prefix + "QUEUED" || status == prefix + "PENDING" || status == prefix + "PROCESSING";
        string? JobId(JsonElement body) => String(Data(body), idField) ?? String(body, idField);
        Exception Failure(JsonElement body) => new ProviderRequestException(
            ProviderErrorText.Sanitize(String(body, "message"), [key]) ?? "Intron did not complete the audio job.", 502);

        async Task<(JsonElement Body, Dictionary<string, string> Headers, TimeSpan? Delay, bool Indeterminate)> Send(
            HttpRequestMessage request, bool allowTimeout, CancellationToken token)
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var responseHeaders = HttpSpeechAudio.Headers(response, key);
            var delay = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            if (!allowTimeout && response.StatusCode == HttpStatusCode.TooManyRequests)
                return (default, responseHeaders, delay, true);
            if (allowTimeout && response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                try
                {
                    var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
                    if (Segment(JobId(body))) return (body, responseHeaders, delay, true);
                }
                catch (Exception e) when (e is JsonException or NotSupportedException) { }
                throw new ProviderRequestException("Intron is unavailable and did not return a recoverable job ID.", 503);
            }
            await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, token);
            return (await NativeHttp.ReadAsync<JsonElement>(response, Json, token), responseHeaders, delay, false);
        }
    }

    private static JsonElement Data(JsonElement raw) => Property(raw, "data");
    private static string? Status(JsonElement raw) => String(Data(raw), "processing_status");
    private static bool Segment(string? value) => value is { Length: > 0 and <= 200 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static string? Field(IReadOnlyDictionary<string, JsonElement> fields, string name)
        => fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string? SpeechLanguage(IReadOnlyDictionary<string, JsonElement>? fields)
        => fields is null ? null : Field(fields, "language");
}
