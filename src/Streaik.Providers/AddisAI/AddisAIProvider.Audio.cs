using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AddisAIProvider : ISpeechProvider, IStreamingSpeechEventsProvider,
    ITranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    internal const string Assets = "addisai-assets";
    private const int MaxAudioBytes = 16 * 1024 * 1024;
    private const string Scribe = "v1/scribe";
    private const string Voice = "v1/voice";
    private static readonly Dictionary<string, string> DefaultVoices = new()
    {
        ["am"] = "am-hamen", ["om"] = "om-bikila", ["ti"] = "ti-berhane", ["sw"] = "sw-rashid",
        ["ha"] = "ha-mustapha", ["sid"] = "sid-tigist", ["wal"] = "wal-tona"
    };
    private static readonly Dictionary<string, string> SpeechLanguages = new()
    {
        ["am"] = "Amharic", ["om"] = "Afaan Oromo", ["ti"] = "Tigrinya", ["sw"] = "Swahili",
        ["ha"] = "Hausa", ["sid"] = "Sidama", ["wal"] = "Wolaytta", ["en"] = "English", ["fr"] = "French"
    };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "input", "text", "language", "voice", "instructions", "speed", "response_format", "stream", "stream_format"
    };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "file", "audio", "language", "language_code", "response_format", "stream", "request_data"
    };

    public bool IsSpeechModel(string model) => AudioLanguage(model, "tts") is not null;
    public bool IsTranscriptionModel(string model) => AudioLanguage(model, "stt") is not null;

    private static string? AudioLanguage(string model, string mode) => model.ToLowerInvariant().Split('/') switch
    {
        [var prefix, var language] when prefix == mode && (mode == "tts" ? DefaultVoices.ContainsKey(language) : SpeechLanguages.ContainsKey(language)) => language,
        _ => null
    };

    private static string RequireAudioLanguage(string model, string mode) => AudioLanguage(model, mode)
        ?? throw new ProviderRequestException($"Unsupported AddisAI {mode} model.", 422);

    private static string? Option(Dictionary<string, object?> options, string name) => options.GetValueOrDefault(name) switch
    {
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        null => null,
        _ => throw new ProviderRequestException($"AddisAI '{name}' must be a string.", 422)
    };

    private static string RequestId(Dictionary<string, object?> options, string name)
    {
        var id = Option(options, name) ?? Guid.NewGuid().ToString("N");
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,128}\z")) throw new ProviderRequestException($"Invalid AddisAI '{name}'.", 422);
        return id;
    }

    private static string VoiceId(string language, string? voice)
    {
        voice ??= DefaultVoices[language];
        if (!voice.StartsWith(language + "-", StringComparison.Ordinal) || !Regex.IsMatch(voice, @"\A[a-z]+-[a-z0-9-]+\z"))
            throw new ProviderRequestException("Choose an Addis Voices 2 voice that matches the model language.", 422);
        return voice;
    }

    private static string OutputFormat(string? format) => format switch
    {
        null or "mp3" or "mp3_44100" => "mp3_44100",
        "wav" or "wav_44100" => "wav_44100",
        "pcm" or "pcm_16000" => "pcm_16000",
        _ => throw new ProviderRequestException("Addis Voices 2 supports MP3, WAV, or PCM.", 422)
    };

    private static string Mime(string format) => format switch
    {
        "mp3_44100" => "audio/mpeg",
        "wav_44100" => "audio/wav",
        _ => "audio/pcm"
    };

    private static Dictionary<string, object?> VoicePayload(string model, string? text, string? voice, string? format,
        IReadOnlyDictionary<string, JsonElement>? options, bool stream)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Addis Voices 2 requires text.");
        var language = RequireAudioLanguage(model, "tts");
        var body = Options(options, SpeechControls);
        var output = OutputFormat(Option(body, "output_format") ?? format);
        if (stream && output != "mp3_44100") throw new ProviderRequestException("Addis Voices 2 HTTP streaming supports MP3 only.", 422);
        body["language"] = language;
        body["text"] = text;
        body["voice_id"] = VoiceId(language, Option(body, "voice_id") ?? voice);
        body["output_format"] = output;
        body["client_request_id"] = RequestId(body, "client_request_id");
        if (!stream) body["stream"] = false;
        return body;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = Options(request.AdditionalProperties, SpeechControls);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        JsonElement raw;
        string format;
        Dictionary<string, object?> metadata;
        if (Option(options, "clip_id") is { } clipId)
        {
            if (!Regex.IsMatch(clipId, @"\A[A-Za-z0-9_-]{1,128}\z")) throw new ProviderRequestException("Invalid Addis Voices 2 clip ID.", 422);
            var language = RequireAudioLanguage(request.Model, "tts");
            raw = await NativeHttp.GetAsync<JsonElement>(client, $"{Voice}/clips/{clipId}", h => h.TryAddWithoutValidation("X-API-Key", key), ct, Json);
            var clip = VoiceClip(raw);
            if (String(clip, "language") is { } actual && actual != language) throw new ProviderRequestException("The Addis Voices 2 clip uses another language.", 422);
            format = OutputFormat(String(clip, "output_format") ?? request.ResponseFormat);
            metadata = new() { ["client_request_id"] = Option(options, "client_request_id") ?? String(clip, "client_request_id") };
        }
        else
        {
            metadata = VoicePayload(request.Model, request.Input, request.Voice, request.ResponseFormat, request.AdditionalProperties, false);
            raw = await PostAsync(client, $"{Voice}/generations", metadata, key, headers, ct);
            format = OutputFormat(String(VoiceClip(raw), "output_format") ?? (string)metadata["output_format"]!);
        }
        using var delivery = clients.CreateClient(Assets);
        var (data, _) = await PublicMediaDelivery.DownloadAsync(delivery, RequiredText(VoiceClip(raw), "audio_url"), Mime(format), MaxAudioBytes, ct);
        return new SpeechProviderResponse(new ByteArrayContent(Convert.FromBase64String(data)) { Headers = { ContentType = new(Mime(format)) } },
            VoiceMetadata(metadata, raw));
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamVoiceAsync(request.Model, VoicePayload(request.Model, request.Input, request.Voice, request.ResponseFormat, request.AdditionalProperties, true), false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(p => p is not { Type: "text", Text: not null } || p.ProviderOptions is not null))
            throw new ProviderRequestException("Addis Voices 2 requires text parts with request-level options.", 422);
        var voices = request.Text.Select(p => p.Voice ?? request.Voice).Distinct().ToArray();
        if (voices.Length != 1) throw new ProviderRequestException("Addis Voices 2 streams use one voice.", 422);
        return StreamVoiceAsync(request.Model, VoicePayload(request.Model, string.Concat(request.Text.Select(p => p.Text)), voices[0],
            request.OutputFormat?.Type, request.ProviderOptions, true), request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamVoiceAsync(string model, Dictionary<string, object?> payload, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (payload.ContainsKey("clip_id")) throw new ProviderRequestException("Retrieve an Addis Voices 2 clip on the buffered speech route.", 422);
        using var client = clients.CreateClient(Id);
        using var request = NativeHttp.Post($"{Voice}/generations/stream", payload, h => h.TryAddWithoutValidation("X-API-Key", RequiredKey(credentials, Id)),
            headers, Json, "application/octet-stream, application/json");
        using var response = await NativeHttp.SendAsync(client, request, ct);
        yield return new SpeechStreamStartPart();
        JsonElement completion;
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            completion = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            using var delivery = clients.CreateClient(Assets);
            var (data, _) = await PublicMediaDelivery.DownloadAsync(delivery, RequiredText(VoiceClip(completion), "audio_url"), "audio/mpeg", MaxAudioBytes, ct);
            yield return VoiceAudio(data, (string)payload["client_request_id"]!);
        }
        else
        {
            if (!response.Headers.TryGetValues("x-addis-audio-protocol", out var values) || !values.Contains("mp3-frames-v1"))
                throw new IOException("Unsupported Addis Voices 2 streaming protocol.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var header = new byte[4];
            var total = 0L;
            while (true)
            {
                await stream.ReadExactlyAsync(header, ct);
                var size = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (size == 0) break;
                if (size > 2 * 1024 * 1024 || (total += size) > MaxAudioBytes) throw new IOException("Addis Voices 2 audio exceeds the streaming limit.");
                var bytes = new byte[size];
                await stream.ReadExactlyAsync(bytes, ct);
                yield return VoiceAudio(Convert.ToBase64String(bytes), (string)payload["client_request_id"]!);
            }
            using var terminal = new MemoryStream();
            var block = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(block, ct)) != 0)
            {
                if (terminal.Length + count > 128 * 1024) throw new IOException("Addis Voices 2 completion exceeds the metadata limit.");
                terminal.Write(block, 0, count);
            }
            terminal.Position = 0;
            completion = await JsonSerializer.DeserializeAsync<JsonElement>(terminal, Json, ct);
        }
        var clip = VoiceClip(completion);
        if (includeRaw) yield return new SpeechRawPart { RawValue = completion };
        yield return new SpeechResponseMetadataPart { ModelId = model, Body = completion };
        yield return new SpeechFinishPart { ProviderMetadata = VoiceMetadata(payload, completion),
            Usage = Property(clip, "usage") is { ValueKind: JsonValueKind.Object } usage ? new() { Raw = Fields(usage) } : null };
    }

    private static SpeechAudioPart VoiceAudio(string audio, string id) => new() { Audio = audio, Id = id, AudioFormat = new() { Type = "mp3" } };

    private static JsonElement VoiceClip(JsonElement raw)
        => Property(raw, "data") is { ValueKind: JsonValueKind.Object } clip && Property(raw, "error").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? clip : throw new JsonException("Addis Voices 2 did not confirm the generation. Retry with the same client_request_id.");

    private static Dictionary<string, JsonElement> VoiceMetadata(Dictionary<string, object?> payload, JsonElement raw)
        => NativeMediaOptions.Metadata(Id, new { client_request_id = payload["client_request_id"], response = raw,
            usage = Property(VoiceClip(raw), "usage") is { ValueKind: JsonValueKind.Object } usage ? (JsonElement?)usage : null });

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var selectedLanguage = RequireAudioLanguage(model, "stt");
        var query = ScribeOptions(selectedLanguage, options, false, false);
        var id = (string)query["request_id"]!;
        using var client = clients.CreateClient(Id);
        client.Timeout = TimeSpan.FromMinutes(10);
        using var request = ScribeUpload(query, audio, mediaType, fileName, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (response.StatusCode == HttpStatusCode.Accepted || IsProcessing(raw))
            raw = await PollScribeAsync(client, id, headers, ct);
        return ScribeResult(raw, selectedLanguage, id);
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var encoded = request.Audio;
        if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && encoded.IndexOf(',') is var comma && comma >= 0)
            encoded = encoded[(comma + 1)..];
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ProviderRequestException("Invalid transcription audio.", 422); }
        using var audio = new MemoryStream(bytes, writable: false);
        var type = request.InputAudioFormat.Type;
        var mime = type.StartsWith("audio/", StringComparison.Ordinal) ? type : type switch { "mp3" => "audio/mpeg", "m4a" => "audio/mp4", _ => $"audio/{type}" };
        await foreach (var part in StreamUploadAsync(request.Model, audio, mime, $"audio.{type.Split('/').Last()}", request.ProviderOptions,
            request.IncludeRawChunks == true, headers, ct)) yield return part;
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamUploadAsync(string model, Stream audio, string mediaType, string fileName,
        IReadOnlyDictionary<string, JsonElement>? options, bool includeRaw, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var language = RequireAudioLanguage(model, "stt");
        var query = ScribeOptions(language, options, true, false);
        var id = (string)query["request_id"]!;
        using var client = clients.CreateClient(Id);
        client.Timeout = TimeSpan.FromMinutes(10);
        using var request = ScribeUpload(query, audio, mediaType, fileName, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        yield return new TranscriptionStreamStartPart();
        JsonElement raw = default;
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (response.StatusCode == HttpStatusCode.Accepted || IsProcessing(raw)) raw = await PollScribeAsync(client, id, headers, ct);
        }
        else
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            var previous = "";
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length > 512 * 1024) throw new IOException("Addis Scribe event exceeds the size limit.");
                if (string.IsNullOrWhiteSpace(line)) continue;
                var evt = JsonSerializer.Deserialize<JsonElement>(line, Json);
                if (includeRaw) yield return new TranscriptionRawPart { RawValue = evt };
                var type = String(evt, "type");
                if (type == "transcript.partial" && String(evt, "text") is { } text)
                {
                    yield return new TranscriptionPartialPart { Id = id, Text = text };
                    if (text.Length > previous.Length && text.StartsWith(previous, StringComparison.Ordinal))
                        yield return new TranscriptionDeltaPart { Id = id, Delta = text[previous.Length..] };
                    previous = text;
                }
                else if (type == "transcript.completed") { raw = evt; break; }
                else if (type == "error") { yield return new TranscriptionErrorPart { Error = Property(evt, "error") }; yield break; }
            }
        }
        var result = ScribeResult(raw, language, id);
        var usage = Property(Property(raw, "data"), "usage");
        yield return new TranscriptionResponseMetadataPart { Body = raw };
        yield return new TranscriptionFinishPart { Text = result.Text, Segments = result.Segments, Language = result.Language,
            DurationInSeconds = result.DurationInSeconds, Usage = Fields(usage), ProviderMetadata = result.ProviderMetadata };
    }

    private HttpRequestMessage ScribeUpload(Dictionary<string, object?> query, Stream audio, string mediaType, string fileName,
        IReadOnlyDictionary<string, string> headers)
    {
        var queryString = string.Join('&', query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(QueryValue(pair.Value))}"));
        var form = new MultipartFormDataContent();
        AddFile(form, "audio", audio, mediaType, fileName);
        var request = new HttpRequestMessage(HttpMethod.Post, $"{Scribe}/transcribe?{queryString}") { Content = form };
        request.Headers.TryAddWithoutValidation("X-API-Key", RequiredKey(credentials, Id));
        NativeHttp.ApplyHeaders(request, headers);
        return request;
    }

    private static string QueryValue(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()!,
        JsonElement element => element.GetRawText(),
        bool boolean => boolean ? "true" : "false",
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""
    };

    private static Dictionary<string, object?> ScribeOptions(string language, IReadOnlyDictionary<string, JsonElement>? options, bool stream, bool live)
    {
        var body = Options(options, TranscriptionControls);
        var backend = Option(body, "backend") ?? "turbo";
        var chunk = Option(body, "chunk") ?? (live ? "320ms" : "1120ms");
        if (backend is not ("turbo" or "standard") || backend == "standard" && language != "am" || chunk is not ("320ms" or "1120ms"))
            throw new ProviderRequestException("Invalid Addis Scribe backend or chunk for this language.", 422);
        if (body.TryGetValue("speakers", out var speakers))
        {
            if (!bool.TryParse(QueryValue(speakers), out var enabled) || enabled && (stream || backend != "turbo" || language is "sw" or "fr"))
                throw new ProviderRequestException("Speaker labels are not available with these Addis Scribe settings.", 422);
            body["speakers"] = enabled;
        }
        if (Option(body, "timestamps") is { } timestamps && (live || timestamps is not ("none" or "word") || stream && timestamps == "word"))
            throw new ProviderRequestException("Word timestamps require a completed Addis Scribe upload.", 422);
        body["backend"] = backend;
        body["chunk"] = chunk;
        body["request_id"] = RequestId(body, "request_id");
        body["language"] = language;
        if (!live) body["stream"] = stream;
        return body;
    }

    private async Task<JsonElement> PollScribeAsync(HttpClient client, string id, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(60));
        var delay = TimeSpan.FromSeconds(5);
        while (true)
        {
            await Task.Delay(delay, deadline.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Scribe}/requests/{id}");
            request.Headers.TryAddWithoutValidation("X-API-Key", RequiredKey(credentials, Id));
            NativeHttp.ApplyHeaders(request, headers);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5);
            if (delay < TimeSpan.FromSeconds(1)) delay = TimeSpan.FromSeconds(1);
            if (response.StatusCode == HttpStatusCode.Conflict && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                var pending = await NativeHttp.ReadAsync<JsonElement>(response, Json, deadline.Token);
                if (String(Property(pending, "error"), "code") == "IN_PROGRESS") continue;
                throw new UpstreamHttpException(response.StatusCode, "Addis Scribe could not recover the request.");
            }
            await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, deadline.Token);
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, deadline.Token);
            if (!IsProcessing(raw)) return raw;
        }
    }

    private static bool IsProcessing(JsonElement raw) => String(Property(raw, "data"), "status") is "queued" or "processing";

    private static TranscriptionResponse ScribeResult(JsonElement raw, string language, string id)
    {
        var data = Property(raw, "data");
        var usage = Property(data, "usage");
        if (String(data, "text") is not { } text || Property(usage, "settled").ValueKind != JsonValueKind.True)
            throw new IOException($"Addis Scribe ended before settlement. Recover the same request_id ({id}).");
        var segments = Property(data, "segments");
        return new()
        {
            Text = text, Language = String(data, "language") ?? language, DurationInSeconds = Number(data, "seconds"),
            Segments = segments.ValueKind == JsonValueKind.Array ? segments.EnumerateArray().Select(s => new TranscriptionSegment
            {
                Text = String(s, "text") ?? "", StartSecond = Number(s, "start") ?? 0, EndSecond = Number(s, "end") ?? 0
            }).ToArray() : [],
            ProviderMetadata = NativeMediaOptions.Metadata(Id, new { request_id = id, usage, response = raw }),
            Response = new() { Body = raw }
        };
    }

    private static double? Number(JsonElement data, string name) => Property(data, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var n) ? n : null;
    private static Dictionary<string, JsonElement> Fields(JsonElement data) => data.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var config = request.SessionConfig;
        string endpoint, socketPath;
        Dictionary<string, object?> body;
        if (AudioLanguage(model, "tts") is { } speech)
        {
            endpoint = "v1/realtime/sessions";
            socketPath = "/api/v1/realtime/voice";
            var options = Options(config?.ProviderOptions, SpeechControls);
            var format = Option(options, "audio_format") ?? "mp3";
            if (format is not ("mp3" or "wav_mp3")) throw new ProviderRequestException("Invalid Addis Voices 2 socket audio format.", 422);
            body = new()
            {
                ["voice_id"] = VoiceId(speech, Option(options, "voice_id") ?? config?.Voice), ["language"] = speech,
                ["audio_format"] = format, ["max_text_characters"] = BoundedInt(options, "max_text_characters", 5000, 5000)
            };
            if (options.ContainsKey("max_audio_seconds")) body["max_audio_seconds"] = BoundedInt(options, "max_audio_seconds", 60, 600);
        }
        else
        {
            endpoint = $"{Scribe}/sessions";
            socketPath = "/api/v1/scribe/stream";
            body = ScribeOptions(RequireAudioLanguage(model, "stt"), config?.ProviderOptions, false, true);
            body = body.Where(pair => pair.Key is "language" or "backend" or "chunk" or "request_id" or "speakers").ToDictionary();
        }
        using var client = clients.CreateClient(Id);
        var response = await PostAsync(client, endpoint, body, RequiredKey(credentials, Id), headers, ct);
        var data = Property(response, "data");
        var token = String(data, "token");
        var url = String(data, "websocket_url");
        var expiry = Property(data, "expires_at");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (token is not { Length: > 0 and <= 4096 } || token.Any(c => c is < '!' or > '~')
            || url != $"wss://api.addisassistant.com{socketPath}" || expiry.ValueKind != JsonValueKind.Number
            || !expiry.TryGetInt64(out var expiresAt) || expiresAt <= now || expiresAt > now + 65)
            throw new JsonException("AddisAI returned an invalid realtime ticket.");
        return new() { Token = token, Url = url, ExpiresAt = expiresAt };
    }

    private static int BoundedInt(Dictionary<string, object?> options, string name, int fallback, int max)
        => options.TryGetValue(name, out var value)
            ? value is JsonElement { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var n) && n >= 1 && n <= max ? n
                : throw new ProviderRequestException($"Invalid Addis Voices 2 '{name}'.", 422)
            : fallback;
}
