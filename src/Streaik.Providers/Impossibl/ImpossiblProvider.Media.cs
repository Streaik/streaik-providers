using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Impossibl;

internal sealed partial class ImpossiblProvider : IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider,
    ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider
{
    private readonly CompatibleTranscriptionEndpoints _transcriptions = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, legacyMetadata: true,
        detectedLanguage: body => Array(Property(body, "languages")).Select(item => String(item, "code")).FirstOrDefault(code => code is not null));

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var assets = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, assets, Id, ApiKey(), request, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Impossibl supports text-to-image generation only.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Impossibl supports text-to-image generation only.", 422);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input) || string.IsNullOrWhiteSpace(request.Voice))
            throw new ProviderRequestException("Impossibl speech requires input and a voice.");
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        // The upstream returns binary audio. The gateway owns client SSE framing.
        foreach (var field in payload.Keys.Where(name => name.Equals("stream_format", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(field);
        return SpeechWire.SendAsync(CreateClient(), Id, payload, ChatAuth(), headers, SpeechWire.Format(request.ResponseFormat), sse: false, ct);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.StreamAsync(request, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.NativeAsync(model, request, headers, ct, bracketArrays: true);
}
