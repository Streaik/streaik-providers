using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ILMU;

internal sealed partial class ILMUProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "stream", "stream_format" };
    private readonly CompatibleTranscriptionEndpoints _transcriptions = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, acceptPlainText: true);

    public bool IsSpeechModel(string model) => model.Contains("text-to-speech", StringComparison.OrdinalIgnoreCase) || HasPart(model, "tts");

    public bool IsTranscriptionModel(string model) => model.Contains("speech-to-text", StringComparison.OrdinalIgnoreCase)
        || HasPart(model, "asr", "stt", "whisper", "transcribe", "transcription");

    private static bool HasPart(string model, params string[] parts)
        => model.Split(['/', '-', '_', '.']).Any(part => parts.Contains(part, StringComparer.OrdinalIgnoreCase));

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("ILMU speech requires text input.");
        if (request.StreamFormat is not (null or "audio" or "sse")) throw new ProviderRequestException("Unsupported ILMU speech stream format.");
        var stream = request.StreamFormat == "sse";
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "input", request.Input);
        if (request.Voice is { } voice) NativeMediaOptions.Set(fields, "voice", voice);
        if (request.ResponseFormat is { } format) NativeMediaOptions.Set(fields, "response_format", format);
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(fields, "instructions", instructions);
        if (request.Speed is { } speed) NativeMediaOptions.Set(fields, "speed", speed);
        NativeMediaOptions.Set(fields, "stream_format", stream ? "sse" : "audio");

        using var client = CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, "audio/speech") { Content = JsonContent.Create(fields, options: Json) };
        message.Headers.Authorization = new("Bearer", ApiKey());
        if (stream) message.Headers.Accept.Add(new("text/event-stream"));
        NativeHttp.ApplyHeaders(message, headers);
        var response = await NativeHttp.SendAsync(client, message, ct);
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (stream && mime == "text/event-stream" || !stream && mime?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true) return response;
        if (!stream && mime is (null or "application/octet-stream"))
        {
            var formatOption = fields.GetValueOrDefault("response_format");
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(AudioMime(formatOption.ValueKind == JsonValueKind.String ? formatOption.GetString() : null));
            return response;
        }
        response.Dispose();
        throw new IOException("ILMU returned an unexpected speech content type.");
    }

    private static string AudioMime(string? format) => format?.ToLowerInvariant() switch
    {
        "wav" => "audio/wav", "opus" => "audio/opus", "aac" => "audio/aac", "flac" => "audio/flac", "pcm" => "audio/pcm",
        "mp3" or null => "audio/mpeg", _ => "application/octet-stream"
    };
}
