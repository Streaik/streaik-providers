using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class FreedomSpeechRegistration
{
    public static IServiceCollection AddFreedomSpeech(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FreedomSpeechProvider.Id, "https://api.freedomspeech.kz/v1/audio/");
        ProviderServiceCollectionExtensions.AddClient(services, FreedomSpeechProvider.Voices, "https://freedomspeech.kz/");
        return services.AddProvider<FreedomSpeechProvider>(FreedomSpeechProvider.Id);
    }
}

internal sealed class FreedomSpeechProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IRawAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "freedomspeech";
    internal const string Voices = Id + "-voices";
    private const string SpeakerNames = "known_speaker_names[]";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "file", "audio" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        foreach (var model in StaticModelListing.Read(Id, ct)) yield return model;

        // The public catalog is on a different origin and includes both builtin and custom voices.
        using var client = clients.CreateClient(Voices);
        var voices = await NativeHttp.GetAsync<JsonElement[]>(client, "api/voices", _ => { }, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in voices)
        {
            if (String(row, "id") is not { } voice || !ValidVoice(voice) || !seen.Add(voice)) continue;
            yield return new() { Id = $"{Id}/{voice}", OwnedBy = "FreedomSpeech", Name = String(row, "name") ?? voice,
                Type = "speech", Tags = ["voice"] };
        }
    }

    private static bool ValidVoice(string voice) => !string.IsNullOrWhiteSpace(voice) && !voice.Contains('/') && !voice.Any(char.IsControl);
    public bool IsSpeechModel(string model) => model == Id || model.StartsWith(Id + "/", StringComparison.Ordinal) && ValidVoice(model[(Id.Length + 1)..]);
    public bool IsTranscriptionModel(string model) => model == Id;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown FreedomSpeech speech model.", 404);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 2000)
            throw new ProviderRequestException("FreedomSpeech requires 1–2,000 characters.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        var voice = request.Model == Id ? request.Voice ?? Option(options, "voice") : request.Model[(Id.Length + 1)..];
        if (voice is null || !ValidVoice(voice)) throw new ProviderRequestException("A FreedomSpeech voice ID is required.");
        var language = Option(options, "language");
        var emotion = Option(options, "emotion");
        if (language is not (null or "kk" or "ru" or "en")) throw new ProviderRequestException("Unsupported FreedomSpeech language.");
        if (emotion is not null && (voice != "tomiris" || emotion is not ("neutral" or "happy" or "sad" or "surprised" or "angry" or "fearful")))
            throw new ProviderRequestException("Only tomiris supports the documented FreedomSpeech emotions.");
        if (request.StreamFormat is not (null or "audio") || (request.ResponseFormat ?? Option(options, "response_format")) is not (null or "wav" or "audio/wav"))
            throw new ProviderRequestException("FreedomSpeech returns WAV audio only.", 422);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outgoing = NativeHttp.Post("speech", new { input = request.Input, voice, language, emotion },
            h => h.Add("X-API-Key", key), headers, Json, "audio/wav");
        using var response = await NativeHttp.SendAsync(client, outgoing, ct);
        if (response.Content.Headers.ContentType?.MediaType != "audio/wav" || response.Content.Headers.ContentLength == 0)
            throw new IOException("FreedomSpeech returned no WAV audio.");
        return HttpSpeechAudio.Take(response, Id, HttpSpeechAudio.Headers(response, key), "wav", 24000, "pcm16");
    }

    private static string? Option(Dictionary<string, JsonElement> options, string name)
        => !options.TryGetValue(name, out var value) ? null : value.ValueKind == JsonValueKind.String ? value.GetString()
            : throw new ProviderRequestException($"Expected a string for '{name}'.");

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Expected one nonempty audio file.");
        var fields = request.Where(x => !Controls.Contains(x.Key)).ToDictionary(x => x.Key, x =>
            x.Key == SpeakerNames ? JsonSerializer.SerializeToElement(x.Value.ToArray()) : JsonSerializer.SerializeToElement(x.Value.ToString()));
        await using var audio = file.OpenReadStream();
        var result = await TranscribeAsync(model, audio, file.ContentType, file.FileName, null, fields, headers, ct);
        return new() { Content = new StringContent(((JsonElement)result.Response.Body!).GetRawText(), Encoding.UTF8, "application/json") };
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown FreedomSpeech transcription model.", 404);
        var fields = NativeMediaOptions.Read(Id, options, Controls, legacyMetadata: true);
        var format = Option(fields, "response_format");
        if (format is not (null or "json" or "diarized_json") || fields.ContainsKey("timestamp_granularities[]") || fields.ContainsKey("timestamp_granularities")
            || fields.TryGetValue("stream", out var stream) && !string.Equals(stream.ToString(), "false", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("FreedomSpeech supports completed json or diarized_json transcription only.", 422);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        if (format is not null) form.Add(new StringContent(format), "response_format");
        if (fields.TryGetValue("prettify", out var prettify))
        {
            if (!bool.TryParse(prettify.ToString(), out var enabled)) throw new ProviderRequestException("prettify must be boolean.");
            form.Add(new StringContent(enabled ? "true" : "false"), "prettify");
        }
        if (fields.TryGetValue(SpeakerNames, out var names) || fields.TryGetValue("known_speaker_names", out names))
        {
            if (names.ValueKind != JsonValueKind.Array || names.GetArrayLength() > 4)
                throw new ProviderRequestException("Expected up to four known speaker names.");
            foreach (var name in names.EnumerateArray())
            {
                if (name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString()))
                    throw new ProviderRequestException("Expected a nonempty speaker name.");
                form.Add(new StringContent(name.GetString()!), SpeakerNames);
            }
        }

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, "transcriptions") { Content = form };
        outgoing.Headers.Add("X-API-Key", key);
        using var response = await NativeHttp.SendAsync(client, outgoing, ct);
        var result = await HttpFileTranscription.ReadTextAsync(response, Id, model, key, "duration", ct);
        // The SDK segment contract carries only text and times; speaker and id stay in the native body.
        result.Segments = HttpFileTranscription.Timings(result.ProviderMetadata![Id], "segments", "text").ToArray();
        return result;
    }
}
