using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal abstract class CompatibleGatewayAudio(IHttpClientFactory clients, IProviderCredentials credentials, string id,
    string? transcriptFormat = null, Action<Dictionary<string, JsonElement>>? transcriptFields = null,
    Func<JsonElement, IEnumerable<JsonElement>>? transcriptSegments = null, Func<JsonElement, string?>? transcriptText = null,
    Func<HttpResponseMessage, decimal?>? transcriptCost = null, Func<JsonElement, string?>? transcriptErrorCode = null,
    Func<JsonElement, decimal?>? transcriptUsageCost = null, bool preserveBatchTranscriptDetails = false)
    : CompatibleChatEmbeddingProvider(clients, credentials, id, ""),
    ISpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, INativeChatOptionsProvider
{
    public bool UsesScopedChatOptions => true;

    protected CompatibleTranscriptionEndpoints Transcriptions { get; } = new(clients, credentials, id, path: "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: transcriptFormat, acceptPlainText: true, acceptSubtitles: true,
        sanitizeResponseMetadata: true, legacyMetadata: true, prepareFields: transcriptFields, transcriptSegments: transcriptSegments,
        transcriptText: transcriptText, preserveJsonMultipart: true, billedCost: transcriptCost, errorCode: transcriptErrorCode,
        usageCost: transcriptUsageCost, preserveBatchStreamDetails: preserveBatchTranscriptDetails);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, ProviderId, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, ProviderId, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    private static readonly HashSet<string> SpeechOptions = new(StringComparer.OrdinalIgnoreCase)
        { "voice", "response_format", "speed", "instructions" };

    protected virtual void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body) { }

    public virtual Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, false, headers, ct);

    protected async Task<HttpResponseMessage> SendSpeechAsync(AudioSpeechRequest request, bool nativeStreaming,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Speech requires text input.");
        var body = NativeOptionsPayload.Build(request, ProviderId, Json, mediaOptions: true, legacyMetadata: true);
        var options = NativeMediaOptions.Read(ProviderId, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase), legacyMetadata: true);
        foreach (var name in SpeechOptions)
            if (options.TryGetValue(name, out var value)) body.TryAdd(name, value);
        body.Remove("stream_format");
        PrepareSpeech(request, body);
        if (nativeStreaming) NativeMediaOptions.Set(body, "streaming", true);
        using var client = CreateClient();
        using var message = NativeHttp.Post("audio/speech", body, Bearer(ApiKey()), headers, Json, "audio/*");
        return await NativeHttp.SendAsync(client, message, ct, errorCode: NativeErrorCode);
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    protected virtual bool NativeTranscriptStreaming => false;
    protected virtual bool AdaptBatchTranscriptToStream => false;

    public virtual Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 })
            throw new ProviderRequestException("Transcription requires one nonempty audio file.");
        if (!NativeTranscriptStreaming && !AdaptBatchTranscriptToStream && request["stream"] == "true")
            throw new ProviderRequestException("This provider supports batch transcription only.", 422);
        return Transcriptions.NativeAsync(model, request, headers, ct, emulateStreaming: AdaptBatchTranscriptToStream, bracketArrays: true);
    }
}
