using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AIgatewayProvider : IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IStreamingTranscriptionProvider
{
    private readonly CompatibleTranscriptionEndpoints _transcriptions = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null);
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "response_format", "speed", "instructions", "stream", "stream_format" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("AIgateway speech requires text input.");
        var format = request.ResponseFormat?.Trim().ToLowerInvariant() switch
        {
            null or "" or "audio/mpeg" or "audio/mp3" => "mp3", "audio/x-wav" => "wav", "audio/ogg" => "opus",
            var value when value.StartsWith("audio/", StringComparison.Ordinal) => value[6..], var value => value
        };
        var payload = ToObject(NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields));
        payload["model"] = request.Model;
        payload["input"] = request.Input;
        payload["response_format"] = format;
        if (request.Voice is { } voice) payload["voice"] = voice;
        if (request.Speed is { } speed) payload["speed"] = speed;
        if (request.Instructions is { } instructions) payload["instructions"] = instructions;

        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(payload, options: Json), "Bearer", ApiKey(), headers, ct);
        var audio = upstream.Content;
        if (audio.Headers.ContentType?.MediaType is null or "application/octet-stream")
            audio.Headers.ContentType = new(format switch
            {
                "wav" => "audio/wav", "pcm" or "pcm16" => "audio/pcm", "opus" => "audio/ogg", "aac" => "audio/aac",
                "flac" => "audio/flac", _ => "audio/mpeg"
            });
        if (audio.Headers.ContentType.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true || audio.Headers.ContentLength == 0)
            throw new IOException("AIgateway returned no valid speech audio.");
        var result = new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new
        {
            contentType = audio.Headers.ContentType.MediaType, contentLength = audio.Headers.ContentLength,
            headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
        }));
        upstream.Content = null;
        return result;
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.NativeAsync(model, request, headers, ct, emulateStreaming: true);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.StreamAsync(request, headers, ct, emulateStreaming: true);
}
