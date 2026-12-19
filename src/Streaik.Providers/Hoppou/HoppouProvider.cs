using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Hoppou;

public static class HoppouRegistration
{
    public static IServiceCollection AddHoppouAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HoppouProvider.Id, "https://api.hoppou.ai/tts/v1/");
        return services.AddProvider<HoppouProvider>(HoppouProvider.Id);
    }
}

internal sealed class HoppouProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, INativeAudioSpeechProvider, IStreamingSpeechProvider, ITranscriptionProvider,
      IRawAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "hoppouai";
    private const string Pocket = "pocket-tts", Omni = "omnivoice", Parakeet = "parakeet";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "stream", "stream_format", "instructions" };
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id,
        path: "audio/transcriptions", includeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true,
        sanitizeResponseMetadata: true, bracketBatchArrays: false);

    public bool IsSpeechModel(string model) => model.Split('/', 2)[0] is Pocket or Omni or "tts-1" or "tts-1-hd";
    public bool IsTranscriptionModel(string model) => model is Parakeet or "whisper-base" or "whisper-1";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        yield return Describe(Pocket, "PocketTTS", "speech");
        yield return Describe(Omni, "OmniVoice", "speech");
        yield return Describe(Parakeet, "Parakeet", "transcription");

        using var client = clients.CreateClient(Id);
        var body = await NativeHttp.GetAsync<JsonElement>(client, "voices/available", NativeHttp.Bearer(key), ct);
        var voices = Property(body, "voices");
        if (voices.ValueKind != JsonValueKind.Array) throw new JsonException("Hoppou returned no voice list.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var voice in voices.EnumerateArray())
        {
            if (String(voice, "voice_id") is not { Length: > 0 } id || !seen.Add(id)) continue;
            var name = String(voice, "name") ?? id;
            var type = String(voice, "type");
            if (type is "builtin" or "custom") yield return Describe($"{Pocket}/{id}", $"PocketTTS · {name}", "speech", ["voice"]);
            if (type == "custom") yield return Describe($"{Omni}/{id}", $"OmniVoice · {name}", "speech", ["voice"]);
        }
    }

    private static Model Describe(string id, string name, string type, string[]? tags = null)
        => new() { Id = id, Name = name, Type = type, Tags = tags, OwnedBy = Id };

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = request.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        return SendSpeechAsync(model, Property(request, "input"), fields, headers, false, ct);
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, headers, false, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, headers, true, ct);

    private Task<HttpResponseMessage> SendSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        var fields = request.AdditionalProperties is null ? new() : new Dictionary<string, JsonElement>(request.AdditionalProperties);
        if (request.Voice is { } voice) NativeMediaOptions.Set(fields, "voice", voice);
        if (request.ResponseFormat is { } requested)
        {
            var format = SpeechWire.Format(requested);
            NativeMediaOptions.Set(fields, "response_format", format == "pcm16" ? "pcm" : format);
        }
        if (request.Speed is { } speed) NativeMediaOptions.Set(fields, "speed", speed);
        return SendSpeechAsync(request.Model, JsonSerializer.SerializeToElement(request.Input), fields, headers, stream, ct);
    }

    private Task<HttpResponseMessage> SendSpeechAsync(string model, JsonElement input, Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        if (!IsSpeechModel(model)) throw new ProviderRequestException("Unknown Hoppou speech model.", 404);
        var body = NativeMediaOptions.Read(Id, fields, SpeechControls, legacyMetadata: true);
        var parts = model.Split('/', 2);
        NativeMediaOptions.Set(body, "model", parts[0]);
        body["input"] = input;
        if (parts is [_, { Length: > 0 } voice]) NativeMediaOptions.Set(body, "voice", voice);
        if (body.GetValueOrDefault("voice") is not { ValueKind: JsonValueKind.String } value || string.IsNullOrWhiteSpace(value.GetString()))
            throw new ProviderRequestException("Hoppou speech requires a voice or a voice-specific model.");
        var format = body.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } requested ? requested.GetString()! : stream ? "pcm" : "mp3";
        var key = RequiredKey(credentials, Id);
        return SpeechWire.SendAsync(clients.CreateClient(Id), Id, body, NativeHttp.Bearer(key), headers, format,
            false, ct, stream ? "audio/speech/stream" : "audio/speech", responseHeaders: response =>
            {
                var safe = NativeHttp.SafeResponseMetadataHeaders(response);
                if (response.Content.Headers.ContentDisposition is { } disposition) safe["Content-Disposition"] = disposition.ToString();
                return safe.Where(pair => !pair.Value.Contains(key, StringComparison.Ordinal)).ToDictionary(StringComparer.OrdinalIgnoreCase);
            });
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Hoppou transcription model.", 404);
        return transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Hoppou transcription model.", 404);
        if (request.Files.Count != 1 || request.Files.GetFile("file")?.Length is not > 0)
            throw new ProviderRequestException("Expected one nonempty audio file.");
        if (bool.TryParse(request["stream"], out var stream) && stream)
            throw new ProviderRequestException("Hoppou transcribes complete audio files only.", 422);
        return transcription.NativeAsync(model, request, headers, ct);
    }
}
