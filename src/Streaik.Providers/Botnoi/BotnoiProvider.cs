using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class BotnoiRegistration
{
    public static IServiceCollection AddBotnoi(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BotnoiProvider.Id, "https://api-voice.botnoi.ai/");
        PublicMediaDelivery.AddClient(services, BotnoiProvider.Assets);
        return services.AddProvider<BotnoiProvider>(BotnoiProvider.Id);
    }
}

internal sealed class BotnoiProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IRawAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "botnoi", Assets = "botnoi-assets";
    private const string VoicePath = "openapi/v1/", GenSubPath = "api/genai/", GenSub = "gensub";
    private const int MediaLimit = 25 * 1024 * 1024;
    private static readonly (string Version, string Name, string Suffix, string? Catalog, int Limit)[] Speech =
    [
        ("v1", "V1 Classic", "", "get_speaker_data", 500),
        ("v2", "V2 Premium", "_v2", "get_speaker_data_v2", 500),
        ("v4", "V4 Expressive", "_v4", "get_speaker_data_v4", 1000),
        ("v4d", "V4 Voice Design", "_v4d", null, 200),
        ("clone", "Voice Clone", "_clone", "get_clone_voices", 1000)
    ];
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "response_format", "stream", "stream_format", "instructions", "botnoi-token" };
    private static readonly HashSet<string> SttControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio", "audio_file", "audio_url", "stream", "response_format", "botnoi-token" };

    public bool IsSpeechModel(string model) => ParseSpeech(model).Version is not null;
    public bool IsTranscriptionModel(string model) => model == GenSub;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        foreach (var profile in Speech) yield return Card(profile.Version, $"Botnoi {profile.Name}");
        yield return new() { Id = GenSub, Name = "Botnoi GenSub", OwnedBy = "Botnoi", Type = "transcription" };

        using var client = clients.CreateClient(Id);
        foreach (var (version, name, _, catalog, _) in Speech)
        {
            if (catalog is null) continue;
            var raw = await NativeHttp.GetAsync<JsonElement>(client, VoicePath + catalog,
                version is "v1" or "clone" ? Auth(key) : static _ => { }, ct);
            var rows = version switch { "v4" => Property(Property(raw, "data"), "data"), "clone" => Property(raw, "data"), _ => raw };
            if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Botnoi did not return a voice list.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows.EnumerateArray())
            {
                var speaker = version == "v4" ? String(row, "voice_id") ?? String(row, "id") : String(row, "speaker_id");
                if (!ValidSpeaker(speaker) || speaker!.Contains(key, StringComparison.Ordinal) || !seen.Add(speaker)) continue;
                var display = String(row, "display_name") ?? String(row, "eng_name") ?? String(row, "name") ?? String(row, "thai_name") ?? speaker;
                var details = new[] { String(row, "language"), String(row, "eng_gender"), String(row, "eng_age_style"), String(row, "style") };
                yield return Card($"{version}/{speaker}", $"Botnoi {name} · {display.Replace(key, "[redacted]", StringComparison.Ordinal)}",
                    string.Join(" · ", details.Where(x => !string.IsNullOrWhiteSpace(x))).Replace(key, "[redacted]", StringComparison.Ordinal));
            }
        }
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (version, endpoint, preset, limit) = ParseSpeech(request.Model);
        if (version is null) throw new ProviderRequestException("Choose a Botnoi speech model.", 422);
        if (request.StreamFormat is not (null or "audio") || !string.IsNullOrWhiteSpace(request.Instructions))
            throw new ProviderRequestException("Botnoi HTTP synthesis uses native speech options and returns completed audio.", 422);
        var fields = Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        var text = string.IsNullOrEmpty(request.Input) ? Option(fields, "text") : request.Input;
        if (string.IsNullOrWhiteSpace(text) || text.EnumerateRunes().Count() > limit)
            throw new ProviderRequestException($"Botnoi {version} requires 1–{limit} characters.", 422);
        Set(fields, "text", text);

        if (version == "v4d")
        {
            if (request.Voice is { Length: > 0 } || fields.ContainsKey("speaker"))
                throw new ProviderRequestException("Botnoi Voice Design uses voice characteristics instead of a speaker ID.", 422);
        }
        else
        {
            var speaker = preset ?? Option(fields, "speaker") ?? request.Voice;
            if (!ValidSpeaker(speaker)) throw new ProviderRequestException("Supply a Botnoi speaker ID from the selected version.", 422);
            Set(fields, "speaker", speaker);
        }

        var format = (Option(fields, "type_media") ?? request.ResponseFormat)?.ToLowerInvariant() switch
        {
            null or "mp3" or "audio/mpeg" or "audio/mp3" => "mp3",
            "wav" or "audio/wav" or "audio/x-wav" => "wav",
            _ => throw new ProviderRequestException("Botnoi supports MP3 and WAV.", 422)
        };
        var legacy = version is "v1" or "v2";
        var save = Option(fields, "save_file") ?? (legacy ? "True" : "true");
        if (!bool.TryParse(save, out _)) throw new ProviderRequestException("Botnoi save_file must be a true/false string.", 422);
        Set(fields, "type_media", format);
        Set(fields, "save_file", save);
        if (version != "v4d" && request.Speed is { } speed) fields.TryAdd("speed", JsonSerializer.SerializeToElement(speed));

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outgoing = NativeHttp.Post(VoicePath + endpoint, fields, Auth(key), EmptyHeaders, Json, "*/*");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        using var response = await SendAsync(client, outgoing, key, token);
        var mime = format == "wav" ? "audio/wav" : "audio/mpeg";
        var actual = response.Content.Headers.ContentType?.MediaType;
        JsonElement safe = default;
        string encoded;
        if (actual == "application/json")
        {
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
            var url = String(raw, "audio_url") ?? throw new JsonException("Botnoi returned no hosted audio URL.");
            if (url.Contains(key, StringComparison.Ordinal)) throw new JsonException("Botnoi returned an unsafe audio URL.");
            using var assets = clients.CreateClient(Assets);
            (encoded, actual) = await PublicMediaDelivery.DownloadAsync(assets, url, mime, MediaLimit, token);
            safe = SafeResult(raw, key, url);
        }
        else
        {
            CheckAudioType(actual, format);
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            encoded = await BoundedBase64Async(stream, MediaLimit, token);
        }
        CheckAudioType(actual, format);
        if (encoded.Length == 0) throw new IOException("Botnoi returned empty audio.");
        var content = new ByteArrayContent(Convert.FromBase64String(encoded));
        content.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(content, safe.ValueKind == JsonValueKind.Object ? Metadata(Id, safe) : null)
        { ResponseBody = safe.ValueKind == JsonValueKind.Object ? safe : null, ResponseHeaders = HttpSpeechAudio.Headers(response, key) };
    }

    private static void CheckAudioType(string? type, string format)
    {
        if (type is not (null or "application/octet-stream") && (format == "wav"
            ? type is not ("audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave")
            : type is not ("audio/mpeg" or "audio/mp3"))) throw new IOException("Botnoi returned an unexpected audio format.");
    }

    private static (string? Version, string? Endpoint, string? Preset, int Limit) ParseSpeech(string model)
    {
        var parts = model.Split('/', 2);
        foreach (var profile in Speech)
            if (profile.Version == parts[0] && (parts.Length == 1 || profile.Catalog is not null && ValidSpeaker(parts[1])))
                return (profile.Version, "generate_audio" + profile.Suffix, parts.Length == 2 ? parts[1] : null, profile.Limit);
        return default;
    }

    private static bool ValidSpeaker(string? speaker) => speaker is { Length: > 0 and <= 200 }
        && speaker.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static Model Card(string id, string name, string? details = null) => new()
        { Id = id, Name = name, Description = details, OwnedBy = "Botnoi", Type = "speech", Tags = ["voice"] };
    private static string? Option(IReadOnlyDictionary<string, JsonElement> fields, string name) => fields.GetValueOrDefault(name) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        _ => throw new ProviderRequestException($"Botnoi {name} must be a string.", 422)
    };

    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();
    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("botnoi-token", key);
    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, string key, CancellationToken ct)
        => NativeHttp.SendAsync(client, request, ct, body => ProviderErrorText.FromJson(body)?.Replace(key, "[redacted]", StringComparison.Ordinal));

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = Read(Id, options, SttControls, legacyMetadata: true);
        return (await UploadAsync(model, audio, mediaType, fileName, language, fields, ct)).ToResult();
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || (request.Files.GetFile("file") ?? request.Files.GetFile("audio_file")) is not { Length: > 0 } file
            || request.ContainsKey("audio_url")) throw new ProviderRequestException("Send a single Botnoi audio file.");
        var format = Format(request["response_format"].ToString(), request["stream"].ToString());
        var options = request.Where(x => !SttControls.Contains(x.Key)).ToDictionary(x => x.Key, x => JsonSerializer.SerializeToElement(x.Value.ToString()));
        foreach (var envelope in new[] { Id, "providerOptions", "providerMetadata" })
            if (options.TryGetValue(envelope, out var value))
            {
                try { options[envelope] = JsonSerializer.Deserialize<JsonElement>(value.GetString()!); }
                catch (JsonException) { throw new ProviderRequestException($"{envelope} must be valid JSON.", 422); }
            }
        var fields = Read(Id, options, SttControls, legacyMetadata: true);
        if (format == "srt") Set(fields, "srt", "yes");
        await using var audio = file.OpenReadStream();
        var result = await UploadAsync(model, audio, file.ContentType, file.FileName, null, fields, ct);
        return result.ToHttp(format);
    }

    internal async Task<TranscriptionResponse> TranscribeUrlAsync(string model, string url, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, CancellationToken ct)
        => (await SubmitUrlAsync(model, url, language, Read(Id, options, SttControls, legacyMetadata: true), ct)).ToResult();

    internal async Task<HttpResponseMessage> TranscribeUrlNativeAsync(string model, JsonElement request, CancellationToken ct)
    {
        if (request.ValueKind != JsonValueKind.Object || Property(request, "file").ValueKind != JsonValueKind.Undefined
            || Property(request, "audio_file").ValueKind != JsonValueKind.Undefined)
            throw new ProviderRequestException("Send a single Botnoi public audio URL.");
        var format = Format(String(request, "response_format"), Property(request, "stream").ToString());
        if (format == "srt") throw new ProviderRequestException("Botnoi subtitles require a multipart upload.", 422);
        var options = request.EnumerateObject().ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal);
        var result = await SubmitUrlAsync(model, String(request, "audio_url"), null, Read(Id, options, SttControls, legacyMetadata: true), ct);
        return result.ToHttp(format);
    }

    private async Task<Transcript> UploadAsync(string model, Stream audio, string mime, string filename, string? language,
        Dictionary<string, JsonElement> fields, CancellationToken ct)
    {
        ValidateStt(model);
        var srt = Option(fields, "srt") ?? "no";
        if (srt is not ("yes" or "no")) throw new ProviderRequestException("Botnoi srt must be yes or no.", 422);
        using var buffered = audio.CanSeek ? null : new MemoryStream(Convert.FromBase64String(await BoundedBase64Async(audio, MediaLimit, ct)), writable: false);
        audio = buffered ?? audio;
        var length = audio.Length - audio.Position;
        if (length <= 0) throw new ProviderRequestException("Expected a nonempty audio file.");
        if (length > MediaLimit) throw new ProviderRequestException("Botnoi audio upload exceeds the Gateway size limit.", 413);
        Set(fields, "language", language ?? Option(fields, "language") ?? "th");
        Set(fields, "srt", srt);
        fields.TryAdd("max_duration", JsonSerializer.SerializeToElement("10"));
        fields.TryAdd("max_silence", JsonSerializer.SerializeToElement("0.3"));
        using var form = new MultipartFormDataContent();
        AddFile(form, "audio_file", audio, mime, filename);
        AddFields(form, ToObject(fields));
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, GenSubPath + "gensub_upload") { Content = form };
        return await SubmitTranscriptionAsync(outgoing, srt == "yes", null, ct);
    }

    private async Task<Transcript> SubmitUrlAsync(string model, string? url, string? language, Dictionary<string, JsonElement> fields, CancellationToken ct)
    {
        ValidateStt(model);
        if (url is null || fields.Keys.Any(x => x is "srt" or "max_duration" or "max_silence"))
            throw new ProviderRequestException("Botnoi URL transcription requires a public audio URL; subtitle controls are upload-only.", 422);
        PublicMediaDelivery.RequirePublicHttpsUri(url);
        Set(fields, "audio_url", url);
        Set(fields, "language", language ?? Option(fields, "language") ?? "th");
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, GenSubPath + "gensub_json") { Content = JsonContent.Create(fields, options: Json) };
        return await SubmitTranscriptionAsync(outgoing, false, url, ct);
    }

    private async Task<Transcript> SubmitTranscriptionAsync(HttpRequestMessage outgoing, bool srt, string? url, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        Auth(key)(outgoing.Headers);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, outgoing, key, ct);
        var headers = HttpSpeechAudio.Headers(response, key);
        if (srt && response.Content.Headers.ContentType?.MediaType is "application/x-subrip" or "text/plain" or "application/octet-stream")
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(await BoundedBase64Async(stream, MediaLimit, ct)));
            return new(text.Replace(key, "[redacted]", StringComparison.Ordinal), null, headers, true);
        }
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key, url);
        var transcript = String(Property(raw, "data"), "transcription") ?? throw new JsonException("Botnoi returned no transcription.");
        if (srt && !string.IsNullOrEmpty(transcript) && !transcript.Contains(" --> ", StringComparison.Ordinal))
            throw new JsonException("Botnoi did not return SRT subtitle text.");
        return new(transcript, raw, headers, srt);
    }

    private void ValidateStt(string model)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Choose Botnoi GenSub for transcription.", 422);
    }

    private static string Format(string? format, string? stream)
    {
        if (!string.IsNullOrEmpty(stream) && !stream.Equals("false", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Botnoi HTTP transcription does not stream.", 422);
        return format switch
        {
            null or "" or "json" or "verbose_json" => "json", "text" or "srt" => format,
            _ => throw new ProviderRequestException("Botnoi transcription supports JSON, text and SRT.", 422)
        };
    }

    private sealed record Transcript(string Text, JsonElement? Raw, Dictionary<string, string> Headers, bool Srt)
    {
        internal TranscriptionResponse ToResult() => new()
        {
            Text = Text, ProviderMetadata = Raw is { } raw ? Metadata(Id, raw) : null,
            Response = new() { Timestamp = DateTime.UtcNow, Body = Raw, Headers = Headers }
        };

        internal HttpResponseMessage ToHttp(string format) => new(HttpStatusCode.OK)
        {
            Content = format == "json" && Raw is { } raw ? new StringContent(raw.GetRawText(), Encoding.UTF8, "application/json")
                : new StringContent(Text, Encoding.UTF8, Srt ? "application/x-subrip" : "text/plain")
        };
    }
}
