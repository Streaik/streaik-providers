using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class WhissleRegistration
{
    public static IServiceCollection AddWhissle(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WhissleProvider.Id, WhissleProvider.BaseUrl + "/");
        return services.AddProvider<WhissleProvider>(WhissleProvider.Id);
    }
}

internal sealed class WhissleProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    internal const string Id = "whissle";
    internal const string BaseUrl = "https://aws-gateway-backend.whissle.ai/bot";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "input", "text", "model", "speed", "instructions", "response_format", "output_format", "stream_format", "stream" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "audio", "file", "model", "response_format", "stream", "timestamp_granularities", "timestamp_granularities[]" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 4 } key || !key.StartsWith("wsk_", StringComparison.Ordinal)) yield break;
        yield return Card("tts", "Whissle Speech", "speech");
        yield return Card("stt", "Whissle Transcription", "transcription");
        yield return Card("stt/en-in-tech-misc", "Whissle en-in-tech-misc", "transcription");

        using var client = clients.CreateClient(Id);
        // The CLI uses models/voices for speech synthesis; /api/voices describes Studio agent voices.
        var voices = await OptionalCatalogAsync(client, "api/models/voices", key, ct);
        var voiceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var voice in Array(Property(voices, "voices")))
        {
            if (String(voice, "id") is not { Length: > 0 and <= 256 } voiceId || voiceId.Any(char.IsControl)
                || voiceId.Contains(key, StringComparison.Ordinal) || !voiceIds.Add(voiceId)) continue;
            yield return Card("tts/" + EncodeVoice(voiceId), DisplayName(voice, voiceId, key), "speech", ["voice"]);
        }

        var agents = await OptionalCatalogAsync(client, "api/agents", key, ct);
        var agentIds = new HashSet<Guid>();
        foreach (var agent in Array(agents))
        {
            if (!Guid.TryParseExact(String(agent, "id"), "D", out var id) || !agentIds.Add(id)) continue;
            var embed = await OptionalCatalogAsync(client, $"api/agents/{id:D}/embed", key, ct);
            if (Property(embed, "embed_enabled").ValueKind != JsonValueKind.True) continue;
            yield return Card($"agents/{id:D}", DisplayName(agent, $"{id:D}", key), "audio", ["realtime", "agent"]);
        }
    }

    private static async Task<JsonElement> OptionalCatalogAsync(HttpClient client, string path, string key, CancellationToken ct)
    {
        try { return await NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct); }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            // Listing models and listing agents may require different scopes on the same workspace key.
            return default;
        }
    }

    private static Model Card(string id, string name, string type, string[]? tags = null)
        => new() { Id = id, Name = name, Type = type, Tags = tags, OwnedBy = "Whissle" };

    private static string DisplayName(JsonElement entry, string fallback, string key)
        => String(entry, "name") is { Length: > 0 } name && !name.Contains(key, StringComparison.Ordinal) ? name : fallback;

    private static bool SimpleVoice(string id) => id is not ("" or "." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static string EncodeVoice(string id) => SimpleVoice(id) ? id : "~" + System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(id));

    private static string? VoiceFromModel(string model)
    {
        if (!model.StartsWith("tts/", StringComparison.Ordinal) || model.Length is <= 4 or > 1371) return null;
        var part = model[4..];
        if (SimpleVoice(part)) return part.Length <= 256 ? part : null;
        if (part[0] != '~') return null;
        try
        {
            var id = Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(part.AsSpan(1)));
            return id.Length is > 0 and <= 256 && !id.Any(char.IsControl) && EncodeVoice(id) == part ? id : null;
        }
        catch (FormatException) { return null; }
    }

    public bool IsSpeechModel(string model) => model == "tts" || VoiceFromModel(model) is not null;
    public bool IsTranscriptionModel(string model) => model is "stt" or "stt/en-in-tech-misc";

    private string WorkspaceKey()
    {
        var key = RequiredKey(credentials, Id);
        return key.Length > 4 && key.StartsWith("wsk_", StringComparison.Ordinal) ? key : throw new ProviderCredentialException(Id);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select a Whissle speech model.", 422);
        if (request.StreamFormat is not (null or "" or "audio")) throw new ProviderRequestException("Whissle speech returns a complete MP3.", 422);
        if (request.ResponseFormat?.ToLowerInvariant() is not (null or "" or "mp3" or "audio/mpeg"))
            throw new ProviderRequestException("Whissle speech returns MP3 audio.", 422);
        if (request.Speed is not null || !string.IsNullOrEmpty(request.Instructions))
            throw new ProviderRequestException("Whissle speech does not support speed or instructions.", 422);
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Whissle requires text to synthesize.", 422);

        var body = Read(Id, request.AdditionalProperties, SpeechControls);
        if (VoiceFromModel(request.Model) is { } selected) Set(body, "voice", selected);
        else if (!string.IsNullOrWhiteSpace(request.Voice)) Set(body, "voice", request.Voice);
        Set(body, "text", request.Input);
        var key = WorkspaceKey();
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("api/models/tts", body, NativeHttp.Bearer(key), headers, Json, "audio/mpeg");
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        if (upstream.Content.Headers.ContentType?.MediaType != "audio/mpeg" || upstream.Content.Headers.ContentLength == 0)
            throw new IOException("Whissle did not return MP3 audio.");
        return HttpSpeechAudio.Take(upstream, Id, HttpSpeechAudio.Headers(upstream, key, "X-Cost-USD", "X-Characters"), "mp3");
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select a Whissle batch transcription model.", 422);
        var key = WorkspaceKey();
        var body = Read(Id, options, TranscriptionControls);
        if (!string.IsNullOrWhiteSpace(language)) Set(body, "language", language);
        if (model.StartsWith("stt/", StringComparison.Ordinal)) Set(body, "model", model[4..]);

        using var client = clients.CreateClient(Id);
        client.Timeout = TimeSpan.FromMinutes(5);
        using var form = new MultipartFormDataContent();
        var recording = new StreamContent(audio);
        recording.Headers.ContentType = MediaTypeHeaderValue.TryParse(mediaType, out var type) ? type : new("application/octet-stream");
        form.Add(recording, "file", fileName);
        foreach (var (name, value) in body)
            if (value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        using var message = new HttpRequestMessage(HttpMethod.Post, "api/models/transcribe") { Content = form };
        message.Headers.Authorization = new("Bearer", key);
        message.Headers.Accept.ParseAdd("application/json");
        NativeHttp.ApplyHeaders(message, headers);
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        var text = String(raw, "text") ?? throw new JsonException("Whissle did not return a transcript.");
        var segments = new List<TranscriptionSegment>();
        foreach (var segment in Array(Property(raw, "segments")))
            if (String(segment, "text") is { } line && Number(segment, "start") is { } start && Number(segment, "end") is { } end && end >= start)
                segments.Add(new() { Text = line, StartSecond = start, EndSecond = end });
        var safe = HttpSpeechAudio.Headers(upstream, key);
        return new()
        {
            Text = text, Segments = segments, Language = String(raw, "language"), DurationInSeconds = Number(raw, "duration_seconds"),
            Warnings = Array(Property(raw, "warnings")).Select(value => (object)value).ToArray(),
            ProviderMetadata = HttpFileTranscription.Metadata(Id, raw, safe),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw, Headers = safe }
        };
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!model.StartsWith("agents/", StringComparison.Ordinal) || !Guid.TryParseExact(model.AsSpan(7), "D", out var agent))
            throw new ProviderRequestException("Whissle realtime is only available for voice agent models.", 422);
        var key = WorkspaceKey();
        using var client = clients.CreateClient(Id);
        // The SDK's body-authenticated mint does not need forwarded headers or caller-supplied overrides.
        using var message = new HttpRequestMessage(HttpMethod.Post, "api/embed/session-token")
            { Content = JsonContent.Create(new { api_key = key, agent_id = $"{agent:D}" }) };
        message.Headers.Accept.ParseAdd("application/json");
        var started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var upstream = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        // The secret is in the request body; do not surface arbitrary upstream error details from this endpoint.
        if (!upstream.IsSuccessStatusCode)
        {
            if ((int)upstream.StatusCode < 400) throw new IOException("Whissle returned an invalid session response.");
            throw new UpstreamHttpException(upstream.StatusCode, "Whissle rejected the voice session request.")
                { RetryAfter = upstream.Headers.RetryAfter?.ToString() };
        }
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var token = String(raw, "token");
        var ttl = Property(raw, "expires_in");
        if (token is not { Length: > 0 and <= 4096 } || token.Any(c => c is < '!' or > '~') || token.Contains(key, StringComparison.Ordinal)
            || token.StartsWith("wsk_", StringComparison.OrdinalIgnoreCase) || token.StartsWith("wpk_", StringComparison.OrdinalIgnoreCase)
            || ttl.ValueKind != JsonValueKind.Number || !ttl.TryGetInt32(out var seconds) || seconds <= 0
            || started + seconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new JsonException("Whissle returned an invalid or expired voice session token.");

        return new() { Token = token, Url = BaseUrl, ExpiresAt = started + seconds };
    }

    private static double? Number(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}
