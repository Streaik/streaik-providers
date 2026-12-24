using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.PyAI;

public static class PyAIRegistration
{
    public static IServiceCollection AddPyAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PyAIProvider.Id, "https://api.pyai.com/v1/");
        return services.AddProvider<PyAIProvider>(PyAIProvider.Id);
    }
}

internal sealed class PyAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, ITranscriptionProvider, IRawAudioTranscriptionProvider,
        IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    internal const string Id = "pyai";
    internal const string Omni = "omni";
    internal const string OriginHeader = "Origin";
    private const string Speak = "pyai-speak";
    private const string Hear = "pyai-hear";
    private const string Socket = "wss://api.pyai.com/v1/omni";
    private const string BrowserSocket = Socket + "?format=pcm16&rate=24000";
    private static readonly HashSet<string> SpeechReserved = new(StringComparer.OrdinalIgnoreCase)
        { "input", "text", "model", "stream_format" };
    private static readonly HashSet<string> SpeechFields = new(StringComparer.Ordinal)
        { "voice", "response_format", "sample_rate", "emotion", "stream", "speech_session_id" };
    private static readonly HashSet<string> HearReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "audio", "file" };
    private static readonly HashSet<string> HearFields = new(StringComparer.Ordinal)
        { "response_format", "language", "redact", "numerals", "smart_format", "dictation", "drop_fillers", "vocabulary", "seed", "temperature" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        yield return Card(Speak, "PyAI Speak", "speech");
        yield return Card(Hear, "PyAI Hear", "transcription");
        yield return Card(Omni, "PyAI Omni", "audio", ["realtime"]);
        using var client = clients.CreateClient(Id);
        JsonElement voices;
        try { voices = await NativeHttp.GetAsync<JsonElement>(client, "voices", h => h.Authorization = new("Bearer", key), ct); }
        catch (UpstreamHttpException e) when (e.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) { yield break; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(voices, "data")))
        {
            if (String(row, "voice_id") is not { } voice || !VoiceId(voice) || voice.Contains(key, StringComparison.Ordinal) || !seen.Add(voice)) continue;
            var name = AgentWireMetadata.VisibleText(String(row, "name") ?? voice, key, true);
            foreach (var surface in Array(Property(row, "available_on")).Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).Distinct())
            {
                if (surface == "speak") yield return Card(Speak + "/" + voice, name, "speech", ["voice"]);
                if (surface == "omni") yield return Card(Omni + "/" + voice, name, "audio", ["realtime", "voice"]);
            }
        }
    }

    public bool IsSpeechModel(string model) => model == Speak || ModelVoice(model, Speak) is not null;
    public bool IsTranscriptionModel(string model) => model == Hear;
    private static bool IsOmniModel(string model) => model == Omni || ModelVoice(model, Omni) is not null;

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeechAsync(AudioSpeechRequest request, bool streaming,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select a PyAI Speak model.", 422);
        if (string.IsNullOrEmpty(request.Input) || request.Input.EnumerateRunes().Count() > 2000)
            throw new ProviderRequestException("PyAI Speak requires 1–2,000 characters of input.");
        var body = Read(Id, request.AdditionalProperties, SpeechReserved);
        if (request.Speed is not null || !string.IsNullOrEmpty(request.Instructions)
            || body.Keys.Any(name => !SpeechFields.Contains(name)))
            throw new ProviderRequestException("Unsupported PyAI Speak option.", 422);
        Set(body, "input", request.Input);
        Set(body, "model", Speak);
        if ((request.Voice ?? StringOption(body, "voice") ?? ModelVoice(request.Model, Speak)) is { Length: > 0 } voice)
            Set(body, "voice", voice);
        if (request.ResponseFormat is { Length: > 0 } format) Set(body, "response_format", format);
        if (streaming) body.TryAdd("stream", JsonSerializer.SerializeToElement(true));

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(body), "Bearer", key, headers, ct);
        var audioFormat = upstream.Content.Headers.ContentType?.MediaType switch
        {
            "audio/wav" => "wav", "audio/mpeg" => "mp3", "audio/ogg" => "opus", "audio/aac" => "aac",
            "audio/flac" => "flac", "audio/pcm" => "pcm", "audio/basic" => StringOption(body, "response_format") ?? "g711_ulaw",
            _ => throw new IOException("PyAI returned an unexpected speech content type.")
        };
        var rate = body.GetValueOrDefault("sample_rate") is { ValueKind: JsonValueKind.Number } hz && hz.TryGetInt32(out var sampleRate) ? sampleRate : 24000;
        if (audioFormat is "g711_alaw" or "g711_ulaw") rate = 8000;
        return HttpSpeechAudio.Take(upstream, Id, HttpSpeechAudio.Headers(upstream, key, "x-pyai-stream", "x-pyai-speech-profile"), audioFormat, rate,
            audioFormat == "pcm" ? "pcm16" : null);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Provide one nonempty PyAI Hear file.");
        var fields = request.Where(x => x.Key != "model").ToDictionary(x => x.Key, x => JsonSerializer.SerializeToElement(x.Value.ToString()));
        using var audio = file.OpenReadStream();
        return await SendHearAsync(model, audio, file.ContentType, file.FileName, null, fields, headers, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var upstream = await SendHearAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        var key = RequiredKey(credentials, Id);
        var raw = upstream.Content.Headers.ContentType?.MediaType == "text/plain"
            ? JsonSerializer.SerializeToElement(new { text = await upstream.Content.ReadAsStringAsync(ct) }, Json)
            : await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        raw = SafeResult(raw, key);
        var segments = new List<TranscriptionSegment>();
        foreach (var segment in Array(Property(raw, "segments")))
            if (String(segment, "text") is { } text && Number(segment, "start") is { } start && Number(segment, "end") is { } end && end >= start)
                segments.Add(new() { Text = text, StartSecond = start, EndSecond = end });
        var safeHeaders = HttpSpeechAudio.Headers(upstream, key);
        return new()
        {
            Text = String(raw, "text") ?? throw new JsonException("PyAI Hear did not return a transcript."),
            Language = String(raw, "language"), DurationInSeconds = Number(raw, "duration") ?? Number(raw, "duration_seconds"), Segments = segments,
            ProviderMetadata = HttpFileTranscription.Metadata(Id, raw, safeHeaders),
            Response = new() { ModelId = model, Body = raw, Headers = safeHeaders, Timestamp = DateTime.UtcNow }
        };
    }

    private async Task<HttpResponseMessage> SendHearAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select the PyAI Hear file transcription model.", 422);
        var fields = Read(Id, options, HearReserved);
        if (fields.Keys.Any(k => !HearFields.Contains(k))) throw new ProviderRequestException("Unsupported PyAI Hear file transcription option.", 422);
        if (StringOption(fields, "response_format") is { } format && format is not ("json" or "text" or "verbose_json"))
            throw new ProviderRequestException("Unsupported PyAI Hear response format.");
        Set(fields, "model", Hear);
        if (!string.IsNullOrWhiteSpace(language)) Set(fields, "language", language);
        else if (StringOption(fields, "language") is { } option && string.IsNullOrWhiteSpace(option)) fields.Remove("language");
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        foreach (var (name, value) in fields)
            if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        using var client = clients.CreateClient(Id);
        client.Timeout = TimeSpan.FromMinutes(5);
        return await SendAsync(client, HttpMethod.Post, "audio/transcriptions", form, "Bearer", RequiredKey(credentials, Id), headers, ct);
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsOmniModel(model) || !headers.TryGetValue(OriginHeader, out var origin) || !IsBrowserOrigin(origin))
            throw new ProviderRequestException("PyAI Omni requires an approved browser origin.", 403);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, "omni/sessions")
        {
            Content = JsonContent.Create(new { allowed_origins = new[] { origin }, ttl_seconds = 60 })
        };
        message.Headers.Authorization = new("Bearer", key);
        using var upstream = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!upstream.IsSuccessStatusCode)
        {
            // This response can contain credentials. Do not copy upstream mint errors into the client or logs.
            if ((int)upstream.StatusCode < 400) throw new IOException("PyAI returned an invalid Omni session response.");
            var description = (int)upstream.StatusCode == 403
                ? "PyAI refused Omni token delegation. Check omni:session scope and project key budget policy."
                : "PyAI rejected the Omni token request.";
            throw new UpstreamHttpException(upstream.StatusCode, description) { RetryAfter = upstream.Headers.RetryAfter?.ToString() };
        }
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var url = String(raw, "url");
        var token = String(raw, "token");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (url is not (Socket or BrowserSocket)
            || token is not { Length: > 14 and <= 4096 } || !token.StartsWith("pyai_live_sess_", StringComparison.Ordinal)
            || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) || token.Contains(key, StringComparison.Ordinal)
            || Property(raw, "expires_at") is not { ValueKind: JsonValueKind.Number } expires || !expires.TryGetInt64(out var milliseconds)
            || milliseconds / 1000 <= now / 1000 || milliseconds > now + 60_000)
            throw new JsonException("PyAI returned an invalid or expired Omni token.");
        // The Gateway token envelope uses epoch seconds; PyAI's native response uses milliseconds.
        return new() { Token = token, Url = url, ExpiresAt = milliseconds / 1000 };
    }

    internal static bool IsBrowserOrigin(string origin) => Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)
        && uri.UserInfo.Length == 0 && !origin.Contains('*') && origin == uri.GetLeftPart(UriPartial.Authority);

    private static bool VoiceId(string id) => id is { Length: > 0 and <= 256 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static string? ModelVoice(string model, string surface) => model.StartsWith(surface + "/", StringComparison.Ordinal)
        && VoiceId(model[(surface.Length + 1)..]) ? model[(surface.Length + 1)..] : null;

    private static Model Card(string id, string name, string type, string[]? tags = null)
        => new() { Id = id, Name = name, Type = type, Tags = tags, OwnedBy = Id };

    private static double? Number(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}
