using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class Token360Provider : ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, IRawAudioTranscriptionProvider
{
    private const int SpeechLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream", "stream_format" };
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, encodeNestedMultipart: true,
        acceptPlainText: true, legacyMetadata: true, acceptSubtitles: true, allowFileUrl: true,
        transcriptText: body => String(body, "text") ?? string.Join(" ", Array(Property(body, "segments")).Select(part => String(part, "text"))));

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = SpeechPayload(request.Model, request.Input, request.ResponseFormat, request.Speed, request.AdditionalProperties);
        if (request.Voice is { Length: > 0 }) NativeVideoMedia.Default(fields, "voice", request.Voice);
        if (request.Instructions is { Length: > 0 }) NativeVideoMedia.Default(fields, "instructions", request.Instructions);
        var speech = await SynthesizeAsync(fields, headers, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(speech.Base64));
        content.Headers.ContentType = new(speech.Mime);
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, speech.Native))
        { ResponseHeaders = speech.Headers, ResponseBody = speech.Native };
    }

    public async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var fields = SpeechPayload(request.Model, request.Input, request.ResponseFormat, request.Speed, request.AdditionalProperties);
        if (request.Voice is { Length: > 0 }) NativeVideoMedia.Default(fields, "voice", request.Voice);
        if (request.Instructions is { Length: > 0 }) NativeVideoMedia.Default(fields, "instructions", request.Instructions);
        await foreach (var part in SpeechEventsAsync(request.Model, fields, headers, ct)) yield return part;
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not [{ } part]) throw new ProviderRequestException("Token360 speech accepts one text part per request.");
        var fields = SpeechPayload(request.Model, part.Text, request.OutputFormat?.Type, request.Speed, request.ProviderOptions, request.Language);
        if ((part.Voice ?? request.Voice) is { Length: > 0 } voice) NativeVideoMedia.Default(fields, "voice", voice);
        if (request.Instructions is { Length: > 0 }) NativeVideoMedia.Default(fields, "instructions", request.Instructions);
        return SpeechEventsAsync(request.Model, fields, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEventsAsync(string model, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var speech = await SynthesizeAsync(payload, headers, ct);
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = String(speech.Native, "model") ?? model, Timestamp = DateTime.UtcNow, Headers = speech.Headers };
        yield return new SpeechAudioPart { Audio = speech.Base64, AudioFormat = new() { Type = speech.Format } };
        yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, speech.Native) };
    }

    private static Dictionary<string, JsonElement> SpeechPayload(string model, string input, string? format, double? speed,
        IReadOnlyDictionary<string, JsonElement>? options, string? language = null)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new ProviderRequestException("Speech input is required.");
        var fields = NativeMediaOptions.Read(Id, options, SpeechControls, legacyMetadata: true);
        NativeMediaOptions.Set(fields, "model", model);
        NativeMediaOptions.Set(fields, "input", input);
        NativeVideoMedia.Default(fields, "response_format", "url");
        if (!string.IsNullOrWhiteSpace(format)) NativeMediaOptions.Set(fields, "audio_format", SpeechWire.Format(format));
        if (speed.HasValue) NativeMediaOptions.Set(fields, "speed", speed.Value);
        if (fields.Remove("language", out var compatibleLanguage)) fields.TryAdd("language_type", compatibleLanguage);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language_type", language);
        return fields;
    }

    private async Task<SpeechResult> SynthesizeAsync(Dictionary<string, JsonElement> payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var audio = String(body, "audio") ?? throw new JsonException("Token360 returned no speech audio.");
        var format = SpeechWire.Format(String(body, "format") ?? StringField(payload, "audio_format"));
        var mime = format switch { "mp3" => "audio/mpeg", "ogg_opus" => "audio/ogg", _ when format is "wav" or "ogg" or "opus" or "aac" or "flac" or "pcm" => "audio/" + format,
            _ => "application/octet-stream" };
        string base64;
        if (Uri.TryCreate(audio, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
        {
            using var delivery = CreateClient(Assets);
            (base64, mime) = await PublicMediaDelivery.DownloadAsync(delivery, audio, mime, SpeechLimit, ct);
        }
        else
        {
            base64 = audio;
            if (audio.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var separator = audio.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
                if (separator <= 5 || !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(audio[5..separator], out var media)
                    || media.MediaType is not { } parsed || !parsed.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                    throw new JsonException("Token360 returned an invalid audio data URL.");
                mime = parsed;
                base64 = audio[(separator + 8)..];
            }
            if (base64.Length > (SpeechLimit + 2) / 3 * 4) throw new ProviderRequestException("Speech output exceeds the inline size limit.", 413);
            try
            {
                var bytes = Convert.FromBase64String(base64);
                if (bytes.Length == 0) throw new JsonException("Token360 returned empty speech audio.");
                if (bytes.Length > SpeechLimit) throw new ProviderRequestException("Speech output exceeds the inline size limit.", 413);
            }
            catch (FormatException) { throw new JsonException("Token360 returned invalid base64 audio."); }
        }
        var native = ToObject(NativeMediaOptions.SafeMediaResult(body, key, [audio]));
        native.Remove("audio");
        return new(base64, mime, format, JsonSerializer.SerializeToElement(native, Json), NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private sealed record SpeechResult(string Base64, string Mime, string Format, JsonElement Native, Dictionary<string, string> Headers);
}
