using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LogfareRegistration
{
    public static IServiceCollection AddLogfare(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LogfareProvider.Id, "https://logfare.ai/v1/");
        PublicMediaDelivery.AddClient(services, LogfareProvider.Assets);
        return services.AddProvider<LogfareProvider>(LogfareProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class LogfareProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider,
      IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "logfare", Assets = "logfare-assets";
    private static readonly HashSet<string> SpeechOptions = new(StringComparer.Ordinal) { "voice", "speed", "response_format" };
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true, sanitizeResponseMetadata: true,
        legacyMetadata: true, bracketBatchArrays: false);

    public bool UsesScopedChatOptions => true;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    protected override string ReadModelType(JsonElement row)
        => base.ReadModelType(row)?.ToLowerInvariant() switch
        {
            "tts" or "text-to-speech" or "speech" => "speech",
            "stt" or "asr" or "transcribe" or "speech-to-text" or "transcription" => "transcription",
            "image" => "image",
            "embed" or "embedding" or "embeddings" => "embedding",
            null or "model" or "audio" => GuessType(String(row, "id") ?? ""),
            _ => "language"
        };

    internal static string GuessType(string model)
    {
        var id = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (id.StartsWith("tts", StringComparison.Ordinal) || id.Contains("-tts", StringComparison.Ordinal)) return "speech";
        if (id.StartsWith("whisper", StringComparison.Ordinal) || id.Contains("transcribe", StringComparison.Ordinal)) return "transcription";
        if (id.StartsWith("dall-e", StringComparison.Ordinal) || id.StartsWith("gpt-image", StringComparison.Ordinal)
            || id.StartsWith("flux-", StringComparison.Ordinal) || id.StartsWith("imagen-", StringComparison.Ordinal)) return "image";
        return id.Contains("embed", StringComparison.Ordinal) ? "embedding" : "language";
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOptions);
        foreach (var name in fields.Keys.Where(name => name.Equals("stream_format", StringComparison.OrdinalIgnoreCase)
            || name.Equals("stream", StringComparison.OrdinalIgnoreCase)).ToArray()) fields.Remove(name);
        var nativeFormat = fields.GetValueOrDefault("response_format");
        var format = SpeechWire.Format(nativeFormat.ValueKind == JsonValueKind.String ? nativeFormat.GetString() : request.ResponseFormat);
        NativeMediaOptions.Set(fields, "response_format", format);
        var auth = ChatAuth();
        return SpeechWire.SendAsync(CreateClient(), Id, fields, auth, headers, format, false, ct);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct); // The gateway frames binary audio as SSE.

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection form, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, form, headers, ct, emulateStreaming: true);
}
