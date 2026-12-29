using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class NanoGPTProvider : IStreamingSpeechProvider, ITranscriptionProvider,
    INativeAudioTranscriptionProvider, IStreamingTranscriptionProvider
{
    private readonly CompatibleTranscriptionEndpoints transcriptions = new(clients, credentials, Id,
        includeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true, sanitizeResponseMetadata: true,
        legacyMetadata: true, preserveJsonMultipart: true, bracketBatchArrays: false, extendedAudioFormats: true, preserveBatchStreamDetails: true);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, true, headers, ct);

    private Task<HttpResponseMessage> SendSpeechAsync(AudioSpeechRequest request, bool stream,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var format = SpeechWire.Format(request.ResponseFormat);
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        foreach (var name in body.Keys.Where(x => x.Equals("stream_format", StringComparison.OrdinalIgnoreCase)).ToArray()) body.Remove(name);
        NativeMediaOptions.Set(body, "response_format", format);
        return SpeechWire.SendAsync(CreateClient(), Id, body, Bearer(ApiKey()), headers, format, false, ct, path: "v1/audio/speech");
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 })
            throw new ProviderRequestException("NanoGPT transcription requires one nonempty audio file.");
        return transcriptions.NativeAsync(model, request, headers, ct, emulateStreaming: true);
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.StreamAsync(request, headers, ct, emulateStreaming: true);
}
