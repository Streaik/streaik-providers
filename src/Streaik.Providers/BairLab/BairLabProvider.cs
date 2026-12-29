using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class BairLabRegistration
{
    public static IServiceCollection AddBairLab(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BairLabProvider.Id, "https://api.bairlab.com/v1/");
        return services.AddProvider<BairLabProvider>(BairLabProvider.Id);
    }
}

internal sealed class BairLabProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : ITranscriptionProvider, IRawAudioTranscriptionProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "bairlab";
    // These are Gateway operation selectors, not upstream model IDs. The documented media endpoints take no model.
    private const string Stt = "stt", Tts = "tts";
    private const int MaxAudioBytes = 25 * 1024 * 1024;
    private static readonly HashSet<string> AsrControls = new(StringComparer.OrdinalIgnoreCase) { "model", "audio", "file", "stream" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "text", "input", "voice", "stream" };

    public bool IsSpeechModel(string model) => model == Tts;
    public bool IsTranscriptionModel(string model) => model == Stt;

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, AsrControls);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        var key = RequiredKey(credentials, Id);
        using var response = await SendTranscriptionAsync(model, audio, mediaType, fileName, fields, key, headers, ct);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(response);
        return new()
        {
            Text = String(raw, "text") ?? throw new JsonException("Missing BairLab transcript text."), Language = String(raw, "language"),
            Segments = HttpFileTranscription.Timings(raw, "segments", "text").ToArray(),
            ProviderMetadata = HttpFileTranscription.Metadata(Id, raw, responseHeaders),
            Response = new() { ModelId = model, Body = raw, Headers = responseHeaders, Timestamp = DateTime.UtcNow }
        };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (bool.TryParse(request["stream"], out var stream) && stream)
            throw new ProviderRequestException("BairLab does not document streaming transcription.", 422);
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Send one nonempty audio file.");

        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in request)
        {
            if (AsrControls.Contains(name)) continue;
            if (name is Id or "providerOptions")
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(value.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else options[name] = JsonSerializer.SerializeToElement(value.ToString());
        }
        var fields = NativeMediaOptions.Read(Id, options, AsrControls);
        await using var audio = file.OpenReadStream();
        return await SendTranscriptionAsync(model, audio, file.ContentType, file.FileName, fields, RequiredKey(credentials, Id), headers, ct);
    }

    private async Task<HttpResponseMessage> SendTranscriptionAsync(string model, Stream audio, string mediaType, string fileName,
        Dictionary<string, JsonElement> fields, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Use the BairLab stt operation.", 422);
        if (audio.CanSeek && audio.Length - audio.Position > MaxAudioBytes)
            throw new ProviderRequestException("BairLab accepts audio files up to 25 MB.", 413);
        if (NativeMediaOptions.StringOption(fields, "response_format") is { Length: > 0 } format && format != "json")
            throw new ProviderRequestException("BairLab transcription returns JSON.", 422);

        using var form = new MultipartFormDataContent();
        AddFile(form, "audio", audio, mediaType, fileName);
        if (NativeMediaOptions.StringOption(fields, "language") is { Length: > 0 } language)
            form.Add(new StringContent(language), "language");
        if (fields.GetValueOrDefault("diarization") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } diarization)
        {
            if (!bool.TryParse(diarization.ToString(), out var enabled)) throw new ProviderRequestException("'diarization' must be a boolean.");
            form.Add(new StringContent(enabled ? "true" : "false"), "diarization");
        }
        using var client = clients.CreateClient(Id);
        return await SendAsync(client, HttpMethod.Post, Stt, form, "Bearer", key, headers, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Use the BairLab tts operation.", 422);
        if (request.StreamFormat is not (null or "audio")) throw new ProviderRequestException("BairLab does not document speech SSE.", 422);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 4096)
            throw new ProviderRequestException("BairLab requires between 1 and 4096 characters of text.", 422);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        if ((request.ResponseFormat ?? NativeMediaOptions.StringOption(options, "response_format")) is not (null or "mp3" or "audio/mpeg"))
            throw new ProviderRequestException("BairLab speech returns MP3 audio.", 422);
        var voice = NativeMediaOptions.StringOption(options, "voice_id") ?? request.Voice;
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("BairLab requires 'voice_id'.", 422);
        using var client = clients.CreateClient(Id);
        using var content = JsonContent.Create(new { text = request.Input, voice_id = voice }, options: Json);
        return await SendAsync(client, HttpMethod.Post, Tts, content, "Bearer", RequiredKey(credentials, Id), headers, ct);
    }
}
