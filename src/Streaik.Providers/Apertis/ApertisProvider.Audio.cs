using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ApertisProvider : IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, includeResponseMetadata: true,
        batchResponseFormat: null, translationPath: "v1/audio/translations");

    public bool IsSpeechModel(string model) => Classify(model) == "speech";
    public bool IsTranscriptionModel(string model) => Classify(model) == "transcription";

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var body = NativeOptionsPayload.Build(request, Id, Json);
        body.Remove("stream_format"); // Apertis returns binary audio; the gateway supplies SSE when requested.
        body.Remove("stream");
        if (!body.ContainsKey("voice")) NativeMediaOptions.Set(body, "voice", "alloy");
        using var upstream = await SendAsync(client, HttpMethod.Post, "v1/audio/speech", JsonContent.Create(body, options: Json), "Bearer", ApiKey(), headers, ct);
        var audio = upstream.Content;
        if (audio.Headers.ContentType?.MediaType is null or "application/octet-stream")
            audio.Headers.ContentType = new((body.TryGetValue("response_format", out var format) && format.ValueKind == JsonValueKind.String ? format.GetString() : null) switch
            {
                "wav" => "audio/wav", "flac" => "audio/flac", "opus" => "audio/ogg", "aac" => "audio/aac", "pcm" => "audio/pcm", _ => "audio/mpeg"
            });
        var metadata = NativeMediaOptions.Metadata(Id, new { contentType = audio.Headers.ContentType?.MediaType, headers = NativeHttp.SafeResponseMetadataHeaders(upstream) });
        upstream.Content = null;
        return new SpeechProviderResponse(audio, metadata);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true);
}
