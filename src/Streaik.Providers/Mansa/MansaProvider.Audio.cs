using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class MansaProvider : IStreamingSpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "text", "stream", "response_format", "stream_format", "speed", "instructions" };
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "audio", "audioBase64", "audioUrl", "stream", "response_format" };

    public bool IsSpeechModel(string model) => model == Speech;
    public bool IsTranscriptionModel(string model) => model == Transcription;

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakCoreAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakCoreAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeakCoreAsync(AudioSpeechRequest request, bool stream, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select the Mansa speech model.", 422);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 8000) throw new ProviderRequestException("Mansa speech requires 1 to 8,000 characters.", 422);
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields, legacyMetadata: true);
        if (request.ResponseFormat is { } format)
        {
            var native = format switch { "wav" or "audio/wav" => "wav", "pcm" or "audio/pcm" => "pcm", _ => null };
            if (native is null && !body.ContainsKey("format")) throw new ProviderRequestException("Mansa speech supports WAV and PCM.", 422);
            if (native is not null) NativeVideoMedia.Default(body, "format", native);
        }
        if (!string.IsNullOrWhiteSpace(request.Voice)) NativeVideoMedia.Default(body, "voice", request.Voice);
        NativeVideoMedia.Default(body, "language", "english");
        NativeMediaOptions.Set(body, "text", request.Input);
        NativeMediaOptions.Set(body, "stream", stream);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "tts", JsonContent.Create(body, options: Json), "Bearer", key, headers, ct);
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (mime is not ("audio/wav" or "audio/wave" or "audio/x-wav" or "audio/pcm" or "application/octet-stream"))
            throw new JsonException("Mansa did not return speech audio.");
        var output = mime == "audio/pcm" || mime == "application/octet-stream"
            && body.GetValueOrDefault("format") is { ValueKind: JsonValueKind.String } requested && requested.GetString() == "pcm" ? "pcm" : "wav";
        return HttpSpeechAudio.Take(response, Id, HttpSpeechAudio.Headers(response, key,
            "X-Duration-Sec", "X-Sampling-Rate", "X-Language", "X-Credits-Consumed"), output);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select the Mansa transcription model.", 422);
        if (audio.CanSeek && audio.Length - audio.Position > 100_000_000) throw new ProviderRequestException("Mansa audio uploads are limited to 100 MB.", 413);
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionFields, legacyMetadata: true);
        NativeVideoMedia.Default(fields, "language", string.IsNullOrWhiteSpace(language) ? "auto" : language);
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(fields));
        AddFile(form, "audio", audio, mediaType, fileName);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "transcribe", form, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var data = Property(raw, "data");
        if (!string.Equals(String(raw, "context"), "ok", StringComparison.OrdinalIgnoreCase)
            || (String(data, "transcript") ?? String(data, "text")) is not { } text) throw new JsonException("Mansa did not return a transcript.");
        var safe = NativeMediaOptions.SafeResult(raw, key);
        return new() { Text = text, DurationInSeconds = Property(data, "durationSeconds") is { ValueKind: JsonValueKind.Number } duration ? duration.GetDouble() : null,
            Language = String(data, "language"), Segments = [], ProviderMetadata = new() { [Id] = safe },
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Body = safe, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }
}
