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

public static class HasabRegistration
{
    public static IServiceCollection AddHasab(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HasabProvider.Id, "https://api.hasab.ai/api/v1/");
        return services.AddProvider<HasabProvider>(HasabProvider.Id);
    }
}

internal sealed class HasabProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IRawAudioTranscriptionProvider,
      IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    internal const string Id = "hasabai";
    private const string Socket = "wss://api.hasab.ai/ws/stream";
    private const string TicketPrefix = Socket + "?ticket=";
    private const long UploadLimit = 100_000_000;
    private static readonly string[] TranscriptionLanguages = ["amh", "eng", "orm", "tir"];
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "text", "input", "voice", "speed", "instructions", "response_format", "output_format", "stream_format", "stream" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio", "response_format", "stream", "timestamp_granularities", "timestamp_granularities[]" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        yield return Card("stt", "Hasab Transcription", "transcription");
        foreach (var language in TranscriptionLanguages)
            yield return Card($"stt/{language}", $"Hasab Transcription ({language})", "transcription");
        yield return Card("tts", "Hasab Speech", "speech", ["realtime"]);
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.GetAsync<JsonElement>(client, "tts/speakers", NativeHttp.Bearer(key), ct);
        var languages = Property(result, "languages");
        if (languages.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Hasab speaker list.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var language in languages.EnumerateObject())
        foreach (var item in Array(language.Value))
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } speaker || !ValidSegment(speaker) || !ValidSegment(language.Name)) continue;
            var slug = $"tts/{language.Name}/{speaker}";
            if (seen.Add(slug)) yield return Card(slug, $"{speaker} ({language.Name})", "speech", ["voice", "realtime"]);
        }
    }

    private static Model Card(string id, string name, string type, string[]? tags = null)
        => new() { Id = id, Name = name, Type = type, Tags = tags, OwnedBy = "Hasab" };

    public bool IsSpeechModel(string model) => Split(model, "tts", 3) is not null;
    public bool IsTranscriptionModel(string model) => Split(model, "stt", 2) is not null;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.StreamFormat == "sse") throw new ProviderRequestException("Hasab streaming speech uses a realtime ticket.", 422);
        if (request.ResponseFormat?.ToLowerInvariant() is not (null or "" or "wav" or "audio/wav"))
            throw new ProviderRequestException("Hasab synthesis returns WAV audio.", 422);
        if (request.Speed is not null || !string.IsNullOrEmpty(request.Instructions))
            throw new ProviderRequestException("Hasab does not support speech speed or instructions.", 422);
        var native = Read(Id, request.AdditionalProperties, SpeechControls);
        var body = SpeechPayload(request.Model, request.Input, request.Voice, native);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("tts/synthesize", body, NativeHttp.Bearer(key), headers, Json, "audio/wav");
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        if (upstream.Content.Headers.ContentType?.MediaType is not ("audio/wav" or "audio/x-wav") || upstream.Content.Headers.ContentLength == 0)
            throw new IOException("Hasab did not return WAV audio.");
        return HttpSpeechAudio.Take(upstream, Id, HttpSpeechAudio.Headers(upstream, key, "Content-Disposition"), "wav");
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var config = request.SessionConfig;
        var native = ReadScoped(Id, config?.ProviderOptions, SpeechControls);
        var text = config?.ProviderOptions?.TryGetValue(Id, out var fields) == true ? String(fields, "text") : null;
        if (!native.ContainsKey("sample_rate") && config?.OutputAudioFormat?.Rate is { } rate) Set(native, "sample_rate", rate);
        var body = SpeechPayload(model, text, config?.Voice, native);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        // The provider publishes a relative TTL, not an absolute expiry. Use the start of the HTTP request as a conservative bound.
        var expiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60;
        var result = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "tts/stream", body, NativeHttp.Bearer(key), headers, Json, ct);
        var url = String(result, "websocket_url");
        var ticket = String(result, "ticket");
        if (ticket is not { Length: > 0 and <= 4096 } || ticket.Any(c => c is < '!' or > '~') || ticket.Contains(key, StringComparison.Ordinal)
            || url is null || !url.StartsWith(TicketPrefix, StringComparison.Ordinal)
            || !Uri.TryCreate(url, UriKind.Absolute, out var target) || !target.IsWellFormedOriginalString()
            || url.AsSpan(TicketPrefix.Length).IndexOfAny('&', '#') >= 0
            || Uri.UnescapeDataString(url[TicketPrefix.Length..]) != ticket
            || expiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new JsonException("Hasab returned an invalid realtime ticket.");
        return new() { Token = ticket, Url = Socket, ExpiresAt = expiresAt };
    }

    private static Dictionary<string, JsonElement> SpeechPayload(string model, string? text, string? voice, Dictionary<string, JsonElement> body)
    {
        var parts = Split(model, "tts", 3) ?? throw new ProviderRequestException("Select a Hasab speech model.", 422);
        if (string.IsNullOrWhiteSpace(text) || text.EnumerateRunes().Count() > 5000)
            throw new ProviderRequestException("Hasab requires 1–5,000 Unicode characters.", 422);
        if (parts.Length > 1) Set(body, "language", parts[1]);
        if (parts.Length > 2) Set(body, "speaker_name", parts[2]);
        else if (!body.ContainsKey("speaker_name") && !string.IsNullOrWhiteSpace(voice)) Set(body, "speaker_name", voice);
        if (string.IsNullOrWhiteSpace(Text(body, "language")) || string.IsNullOrWhiteSpace(Text(body, "speaker_name")))
            throw new ProviderRequestException("Hasab requires a language and speaker_name.", 422);
        Set(body, "text", text);
        return body;
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request["stream"].ToString() is not ("" or "false" or "0")) throw new ProviderRequestException("Hasab transcription is not streamed.", 422);
        var format = request["response_format"].ToString();
        if (format is not ("" or "json" or "text" or "verbose_json")) throw new ProviderRequestException("Unsupported transcription response format.", 422);
        if (request.Files.Count != 1 || (request.Files.GetFile("audio") ?? request.Files.GetFile("file")) is not { Length: > 0 } file)
            throw new ProviderRequestException("Hasab requires one nonempty audio file.", 422);

        var options = new Dictionary<string, JsonElement>();
        foreach (var (name, value) in request)
        {
            if (TranscriptionControls.Contains(name)) continue;
            if (name is "providerOptions" or Id)
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(value.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON.", 422); }
            }
            else Set(options, name, value.ToString());
        }
        var body = Read(Id, options, TranscriptionControls);
        // The native audio upload owns `language` as the translation target. On the compatible
        // file upload it can also mean the source language, but only when not translating.
        var language = file.Name == "file" ? TakeSourceLanguageAlias(body) : null;
        if (format == "verbose_json") body.TryAdd("timestamp", JsonSerializer.SerializeToElement(true));
        await using var audio = file.OpenReadStream();
        var key = RequiredKey(credentials, Id);
        using var upstream = await UploadAsync(model, audio, file.ContentType, file.FileName, language, body, key, headers, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        var response = new HttpResponseMessage(upstream.StatusCode) { Content = format == "text"
            ? new StringContent(Transcript(raw), Encoding.UTF8, "text/plain") : System.Net.Http.Json.JsonContent.Create(raw, options: Json) };
        foreach (var (name, value) in HttpSpeechAudio.Headers(upstream, key))
            if (!name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Read(Id, options, TranscriptionControls);
        language ??= TakeSourceLanguageAlias(body);
        var key = RequiredKey(credentials, Id);
        using var upstream = await UploadAsync(model, audio, mediaType, fileName, language, body, key, headers, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        var segments = new List<TranscriptionSegment>();
        foreach (var item in Array(Property(raw, "timestamp")))
            if (String(item, "content") is { } content && Number(item, "start") is { } start && Number(item, "end") is { } end && end >= start)
                segments.Add(new() { Text = content, StartSecond = start, EndSecond = end });
        var safe = HttpSpeechAudio.Headers(upstream, key);
        return new() { Text = Transcript(raw), Segments = segments.ToArray(), Language = Text(body, "source_language") ?? "amh",
            DurationInSeconds = Number(Property(raw, "audio"), "duration_in_seconds"), ProviderMetadata = HttpFileTranscription.Metadata(Id, raw, safe),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw, Headers = safe } };
    }

    private async Task<HttpResponseMessage> UploadAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        Dictionary<string, JsonElement> body, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var parts = Split(model, "stt", 2) ?? throw new ProviderRequestException("Select a Hasab transcription model.", 422);
        if (audio.CanSeek && audio.Length > UploadLimit) throw new ProviderRequestException("Hasab accepts audio up to 100 MB.", 413);
        if (parts.Length > 1) Set(body, "source_language", parts[1]);
        else if (!body.ContainsKey("source_language") && !string.IsNullOrWhiteSpace(language)) Set(body, "source_language", language);
        using var client = clients.CreateClient(Id);
        client.Timeout = TimeSpan.FromMinutes(10);
        using var form = new MultipartFormDataContent();
        var recording = new StreamContent(audio);
        recording.Headers.ContentType = MediaTypeHeaderValue.TryParse(mediaType, out var parsed) ? parsed : new("application/octet-stream");
        form.Add(recording, "audio", fileName);
        foreach (var (name, value) in body)
        {
            if (value.ValueKind == JsonValueKind.Null) continue;
            var field = FormValue(value);
            if (name is ("translate" or "summarize" or "timestamp" or "is_meeting" or "diarize") && field is not ("true" or "false" or "1" or "0"))
                throw new ProviderRequestException($"Hasab '{name}' must be true, false, 1 or 0.", 422);
            form.Add(new StringContent(field), name);
        }
        using var message = new HttpRequestMessage(HttpMethod.Post, "upload-audio") { Content = form };
        message.Headers.Authorization = new("Bearer", key);
        message.Headers.Accept.ParseAdd("application/json");
        NativeHttp.ApplyHeaders(message, headers);
        return await NativeHttp.SendAsync(client, message, ct);
    }

    private static string Transcript(JsonElement raw) => String(raw, "transcription") ?? throw new JsonException("Hasab did not return a transcript.");
    private static string? TakeSourceLanguageAlias(Dictionary<string, JsonElement> body)
    {
        if (body.ContainsKey("source_language") || body.TryGetValue("translate", out var translate) && FormValue(translate) is ("true" or "1")) return null;
        return body.Remove("language", out var language) && language.ValueKind == JsonValueKind.String ? language.GetString() : null;
    }
    private static string FormValue(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
    private static double? Number(JsonElement item, string name) => Property(item, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var value) ? value : null;
    private static string? Text(Dictionary<string, JsonElement> fields, string name) => fields.TryGetValue(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    private static string[]? Split(string model, string prefix, int count) => model.Split('/') is var parts && parts[0] == prefix
        && parts.Length <= count && parts.All(ValidSegment) ? parts : null;
    private static bool ValidSegment(string text) => text.Length is > 0 and <= 128 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
