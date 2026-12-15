using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Vercel.Models;

namespace Streaik.Providers;

internal sealed partial class ZenlayerProvider : ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider
{
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "v1/audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, parseSubRip: true, sanitizeResponseMetadata: true, encodeNestedMultipart: true);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.StreamAsync(request, headers, ct, emulateStreaming: true);
}
