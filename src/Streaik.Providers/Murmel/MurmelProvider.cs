using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class MurmelRegistration
{
    public static IServiceCollection AddMurmel(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MurmelProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.murmel.eu/v1/");
            // The documented synchronous operations may take up to 10 minutes.
            client.Timeout = TimeSpan.FromMinutes(11);
        });
        return services.AddProvider<MurmelProvider>(MurmelProvider.Id);
    }
}

internal sealed class MurmelProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "murmel";
    private const string Speech = "speech", Transcription = "transcribe";
    private static readonly HashSet<string> NoReservedFields = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] TranscriptionFields = ["language", "store", "identify_speakers", "hotwords"];

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        yield return Card(Transcription, "Murmel Transcription", "transcription");
        yield return Card(Speech, "Murmel Speech", "speech");
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "voices", Auth(key), ct);
        if (Property(raw, "voices") is not { ValueKind: JsonValueKind.Array } voices) throw new JsonException("Murmel did not return a voices array.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var voice in Array(voices))
        {
            if (String(voice, "id") is not { } id || !VoiceId(id) || id.Contains(key, StringComparison.Ordinal) || !seen.Add(id)) continue;
            // Account-specific entries stay in the authenticated catalog. Signed audio samples are not model metadata.
            var name = String(voice, "name");
            yield return Card($"{Speech}/{id}", string.IsNullOrWhiteSpace(name) || name.Contains(key, StringComparison.Ordinal) ? id : name, "speech", ["voice"]);
        }
    }

    public bool IsSpeechModel(string model) => model == Speech || SelectedVoice(model) is not null;
    public bool IsTranscriptionModel(string model) => model == Transcription;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Choose a Murmel speech model or voice.", 422);
        var options = Read(Id, request.AdditionalProperties, NoReservedFields);
        RejectCallback(options);
        var voice = SelectedVoice(request.Model) ?? StringOption(options, "voice") ?? request.Voice;
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Select a Murmel voice from the voice catalog.", 422);
        var format = StringOption(options, "response_format") ?? request.ResponseFormat;
        if (format is not (null or "mp3" or "audio/mpeg")) throw new ProviderRequestException("Murmel speech outputs MP3 audio.", 422);
        var body = new Dictionary<string, JsonElement>();
        Set(body, "text", request.Input);
        Set(body, "voice", voice);
        Set(body, "response_format", "mp3");
        if (options.TryGetValue("name", out var name)) body["name"] = name;
        if (options.TryGetValue("speed", out var speed)) body["speed"] = speed;
        else if (request.Speed is { } rate) Set(body, "speed", rate);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("speech", body, Auth(key), headers, Json, "audio/mpeg");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        return HttpSpeechAudio.Take(response, Id, HttpSpeechAudio.Headers(response, key), "mp3");
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Choose Murmel file transcription.", 422);
        var native = Read(Id, options, NoReservedFields);
        RejectCallback(native);
        var fields = new JsonObject();
        foreach (var name in TranscriptionFields)
            if (native.TryGetValue(name, out var value)) fields[name] = Copy(value);
        if (!fields.ContainsKey("language") && !string.IsNullOrWhiteSpace(language)) fields["language"] = language;
        using var form = new MultipartFormDataContent();
        AddFields(form, fields);
        AddFile(form, "audio", audio, mediaType, fileName);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, "transcribe") { Content = form };
        Auth(key)(message.Headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        if (String(raw, "status") == "failed") throw new IOException(ProviderErrorText.Sanitize(String(raw, "error"), [key]) ?? "Murmel transcription failed.");
        var safeHeaders = HttpSpeechAudio.Headers(response, key);
        return new() { Text = String(raw, "text") ?? throw new JsonException("Murmel did not return a transcript."),
            Language = String(raw, "language"), DurationInSeconds = HttpFileTranscription.Number(raw, "duration_seconds"),
            Segments = HttpFileTranscription.Timings(raw, "segments", "text").ToArray(),
            ProviderMetadata = HttpFileTranscription.Metadata(Id, raw, safeHeaders),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw, Headers = safeHeaders } };
    }

    private static void RejectCallback(Dictionary<string, JsonElement> options)
    {
        if (options.Keys.Any(name => name.Equals("callback_url", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("Murmel callbacks are not supported.", 422);
    }

    private static string? SelectedVoice(string model) => model.StartsWith(Speech + "/", StringComparison.Ordinal)
        && VoiceId(model[(Speech.Length + 1)..]) ? model[(Speech.Length + 1)..] : null;
    private static bool VoiceId(string id) => id is { Length: > 0 and <= 255 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("X-API-Key", key);
    private static Model Card(string id, string name, string type, string[]? tags = null)
        => new() { Id = id, Name = name, Type = type, Tags = tags, OwnedBy = "Murmel" };
}
