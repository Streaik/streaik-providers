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

namespace Streaik.Providers.Melious;

public static class MeliousRegistration
{
    public static IServiceCollection AddMelious(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MeliousProvider.Id, "https://api.melious.ai/v1/");
        return services.AddProvider<MeliousProvider>(MeliousProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class MeliousProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider,
      IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "melious";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: "json", sanitizeResponseMetadata: true,
        acceptPlainText: true, acceptSubtitles: true, legacyMetadata: true, bracketBatchArrays: false,
        prepareFields: PrepareTranscription);

    bool INativeChatOptionsProvider.UsesScopedChatOptions => true;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => _transcription.StreamAsync(request, headers, ct, emulateStreaming: true);

    private static void PrepareTranscription(Dictionary<string, JsonElement> fields)
    {
        if (fields.Keys.Any(name => name.TrimEnd('[', ']').ToLowerInvariant() is "chunking_strategy" or "include" or "known_speaker_names"
            or "known_speaker_references" or "timestamp_granularities"))
            throw new ProviderRequestException("Melious does not support transcription chunking, include, speaker references, or timestamp granularities.", 422);
        if (fields.TryGetValue("temperature", out var temperature) && temperature.ValueKind != JsonValueKind.Null
            && (!double.TryParse(temperature.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
                || !double.IsFinite(value) || value is < 0 or > 1))
            throw new ProviderRequestException("Melious transcription temperature must be between 0 and 1.");
        if (!fields.TryGetValue("response_format", out var format) || format.ValueKind == JsonValueKind.Null)
            NativeMediaOptions.Set(fields, "response_format", "json");
        else if (format.ValueKind != JsonValueKind.String || format.GetString() is not ("json" or "verbose_json" or "text" or "srt" or "vtt"))
            throw new ProviderRequestException("Unsupported Melious transcription response format.", 422);
    }
}
