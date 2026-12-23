using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class OpenSpeechRegistration
{
    public static IServiceCollection AddOpenSpeech(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OpenSpeechProvider.Id, "https://app.openspeech.dev/api/");
        return services.AddProvider<OpenSpeechProvider>(OpenSpeechProvider.Id, "Idempotency-Key");
    }
}

internal sealed class OpenSpeechProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "openspeech";
    private const int AudioLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "text", "input", "stream_format", "response_format" };

    // Public capability catalog snapshot, version 2026-09-20.1. Discovery is informational;
    // the provider validates submissions and replays against the original request, not this snapshot.
    private static readonly Preset[] Presets =
    [
        new("kokoro-82m", "Kokoro-82M", 2000, "Bella"),
        new("chatterbox-turbo", "Chatterbox Turbo", 500, "Andy"),
        new("orpheus-tts", "Orpheus TTS", 300, "Tara"),
        new("qwen3-tts", "Qwen3-TTS", 1000, "Serena"),
        new("chatterbox", "Chatterbox", 1000, "Default"),
        new("chatterbox-multilingual", "Chatterbox Multilingual", 300, "English default"),
        new("csm-1b", "Sesame CSM 1B", 200, "Speaker 0"),
        new("parler-tts", "Parler TTS", 300, "Warm narrator"),
        new("pheme", "Pheme", 300, "Male preset"),
        new("inworld-realtime-tts-2", "Inworld Realtime TTS 2", 2000, "Ashley"),
        new("inworld-realtime-tts-1.5-mini", "Inworld TTS 1.5 Mini", 2000, "Ashley"),
        new("inworld-realtime-tts-1.5-max", "Inworld TTS 1.5 Max", 2000, "Ashley"),
        new("minimax-speech-2.8-hd", "MiniMax Speech 2.8 HD", 2000, "Wise lady"),
        new("minimax-speech-2.8-turbo", "MiniMax Speech 2.8 Turbo", 2000, "Wise lady"),
        new("elevenlabs-v3", "ElevenLabs v3", 2000, "Rachel", "mp3"),
        new("elevenlabs-flash-v2.5", "ElevenLabs Flash v2.5", 2000, "Rachel", "mp3"),
        new("elevenlabs-turbo-v2.5", "ElevenLabs Turbo v2.5", 2000, "Rachel", "mp3"),
        new("elevenlabs-v2-multilingual", "ElevenLabs Multilingual v2", 2000, "Rachel", "mp3"),
        new("gemini-3.1-flash-tts", "Gemini 3.1 Flash TTS", 1000, "Kore")
    ];
    private static readonly (string Id, string Name, string Accent)[] KokoroVoices =
    [
        ("af_bella", "Bella", "American English"), ("af_nicole", "Nicole", "American English"),
        ("am_michael", "Michael", "American English"), ("am_adam", "Adam", "American English"),
        ("bf_emma", "Emma", "British English"), ("bm_george", "George", "British English"),
        ("af_sky", "Sky", "American English"), ("am_onyx", "Onyx", "American English")
    ];

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var model in Presets)
        {
            ct.ThrowIfCancellationRequested();
            var kokoro = model.Id == "kokoro-82m";
            var details = $"{model.MaxCharacters} characters · {model.Format.ToUpperInvariant()}";
            yield return Entry(model.Id, model.Name, $"Default: {model.DefaultName} ({(kokoro ? "af_bella" : "preset")}) · {details}");
            foreach (var (voice, name, accent) in kokoro ? KokoroVoices : [("preset", model.DefaultName, "English preset")])
                yield return Entry($"{model.Id}/{voice}", $"{model.Name} · {name}", $"{accent} · {details}", ["voice"]);
        }
        await Task.CompletedTask;

        static Model Entry(string id, string name, string description, string[]? tags = null)
            => new() { Id = id, Name = name, Description = description, OwnedBy = Id, Type = "speech", Tags = tags };
    }

    public bool IsSpeechModel(string model) => model.Split('/', 2) is [var engine, ..] && Presets.Any(preset => preset.Id == engine);
    public bool IsTranscriptionModel(string model) => false;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (model, selectedVoice) = SplitModel(request.Model);
        var options = Read(Id, request.AdditionalProperties, Reserved);
        if (request.StreamFormat is not (null or "audio") || options.GetValueOrDefault("stream").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False))
            throw new ProviderRequestException("OpenSpeech returns completed audio, not upstream speech streams.", 422);
        options.Remove("stream");
        if (request.Speed is not null || !string.IsNullOrWhiteSpace(request.Instructions)
            || options.Keys.Any(name => name is not ("voice" or "catalogVersion")))
            throw new ProviderRequestException("OpenSpeech supports only voice and catalogVersion overrides.", 422);
        var voice = selectedVoice ?? request.Voice ?? OptionalString(options, "voice");
        var version = OptionalString(options, "catalogVersion");
        var body = new Dictionary<string, string> { ["model"] = model, ["text"] = request.Input };
        if (voice is not null) body["voice"] = voice;
        if (version is not null) body["catalogVersion"] = version;

        var idempotency = headers.GetValueOrDefault("Idempotency-Key") ?? Guid.NewGuid().ToString("D");
        if (idempotency.Length != 36 || !Guid.TryParseExact(idempotency, "D", out _))
            throw new ProviderRequestException("OpenSpeech Idempotency-Key must be a UUID.");
        var key = RequiredKey(credentials, Id);
        var auth = NativeHttp.Bearer(key);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        try
        {
            var job = await NativeHttp.PostAsync<Dictionary<string, string>, JsonElement>(client, "generate", body, auth,
                new Dictionary<string, string> { ["Idempotency-Key"] = idempotency }, Json, token);
            if (String(job, "id") is not { Length: > 0 and <= 256 } id || id.Any(char.IsControl))
                throw new JsonException("OpenSpeech did not return a valid recording ID.");
            var query = "?id=" + Uri.EscapeDataString(id);
            while (String(job, "status") == "processing")
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                job = await NativeHttp.GetAsync<JsonElement>(client, "generate" + query, auth, token);
                if (String(job, "id") != id) throw new JsonException("OpenSpeech returned a different recording ID.");
            }
            if (String(job, "status") == "failed")
                throw new ProviderRequestException("OpenSpeech recording failed. No audio was returned.", 502);
            if (String(job, "status") != "succeeded") throw new JsonException("Unknown OpenSpeech recording status.");

            // Ignore URLs in job JSON. Only the canonical download endpoint receives the credential.
            using var download = new HttpRequestMessage(HttpMethod.Get, "audio" + query);
            auth(download.Headers);
            using var response = await NativeHttp.SendAsync(client, download, token);
            var format = response.Content.Headers.ContentType?.MediaType switch
            {
                "audio/wav" or "audio/x-wav" or "audio/wave" => "wav",
                "audio/mpeg" or "audio/mp3" => "mp3",
                _ => throw new IOException("OpenSpeech did not return WAV or MP3 audio.")
            };
            if (response.Content.Headers.ContentLength > AudioLimit)
                throw new ProviderRequestException("OpenSpeech audio exceeds the gateway's size limit.", 413);
            await using var source = await response.Content.ReadAsStreamAsync(token);
            var bytes = await BoundedBytesAsync(source, AudioLimit, token);
            if (bytes.Count == 0) throw new IOException("OpenSpeech returned empty audio.");
            var audio = new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count);
            audio.Headers.ContentType = new(format == "wav" ? "audio/wav" : "audio/mpeg");
            var safe = HttpSpeechAudio.Headers(response, key, "Content-Disposition");
            safe["Content-Type"] = audio.Headers.ContentType.ToString();
            var result = HttpSpeechAudio.Take(response, Id, safe, format, replacement: audio);
            result.Headers.CacheControl = new() { Private = true, NoStore = true };
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderRequestException("OpenSpeech did not return audio in time. Retry with the same Idempotency-Key if one was supplied.", 504);
        }
    }

    private static (string Model, string? Voice) SplitModel(string model) => model.Split('/', 2) switch
    {
        [var engine] when NativeVideoMedia.ValidId(engine) => (engine, null),
        [var engine, var voice] when NativeVideoMedia.ValidId(engine) && NativeVideoMedia.ValidId(voice) => (engine, voice),
        _ => throw new ProviderRequestException("Choose a valid OpenSpeech model and voice.")
    };

    private static string? OptionalString(Dictionary<string, JsonElement> options, string name) => options.GetValueOrDefault(name) switch
    {
        { ValueKind: JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        _ => throw new ProviderRequestException($"OpenSpeech {name} must be a string.")
    };

    private sealed record Preset(string Id, string Name, int MaxCharacters, string DefaultName, string Format = "wav");
}
