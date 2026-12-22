using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class OpenAdapterRegistration
{
    public static IServiceCollection AddOpenAdapter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OpenAdapterProvider.Id, "https://api.openadapter.in/v1/");
        return services.AddProvider<OpenAdapterProvider>(OpenAdapterProvider.Id);
    }
}

internal sealed class OpenAdapterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IMessagesProvider, INativeChatOptionsProvider,
      IStreamingSpeechProvider, IRawAudioTranscriptionProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "openadapter";
    private readonly BearerTextEndpoints _messages = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true, legacyMetadata: true, sanitizeResponseMetadata: true);
    private static readonly HashSet<string> SpeechOverrides = new(StringComparer.Ordinal) { "voice", "speed", "response_format" };

    public bool UsesScopedChatOptions => true;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.StreamMessageAsync(request, headers, ct);

    public bool IsSpeechModel(string model)
    {
        var name = LocalName(model);
        return name is "tts" or "speech" or "text-to-speech"
            || name.StartsWith("tts-", StringComparison.Ordinal) || name.EndsWith("-tts", StringComparison.Ordinal);
    }

    public bool IsTranscriptionModel(string model)
    {
        var name = LocalName(model);
        return name is "stt" or "asr" or "whisper" or "transcribe" or "transcription"
            || name.StartsWith("whisper-", StringComparison.Ordinal) || name.EndsWith("-transcribe", StringComparison.Ordinal);
    }

    protected override string? ReadModelType(JsonElement model)
    {
        var type = base.ReadModelType(model)?.ToLowerInvariant();
        if (type is "tts" or "text-to-speech") return "speech";
        if (type is "asr" or "stt" or "speech-to-text") return "transcription";
        if (type is "embedding" or "embeddings") return "embedding";
        if ((type is null or "model" or "audio") && String(model, "id") is { } id)
        {
            if (IsSpeechModel(id)) return "speech";
            if (IsTranscriptionModel(id)) return "transcription";
        }
        return type;
    }

    private static string LocalName(string model) => model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOverrides);
        if (string.IsNullOrWhiteSpace(Text("input")) || string.IsNullOrWhiteSpace(Text("voice")))
            throw new ProviderRequestException("OpenAdapter speech requires input and a voice.");
        body.Remove("stream_format"); // The upstream always returns binary audio.
        body.Remove("stream");
        body.Remove("instructions");
        var format = Text("response_format")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(format)) format = "mp3";
        NativeMediaOptions.Set(body, "response_format", format);

        var key = ApiKey();
        using var client = CreateClient();
        using var content = JsonContent.Create(body, options: Json);
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/speech", content, "Bearer", key, headers, ct);
        var mime = upstream.Content.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream") upstream.Content.Headers.ContentType = new(format switch
        {
            "wav" => "audio/wav", "opus" => "audio/ogg", "aac" => "audio/aac", "flac" => "audio/flac",
            "pcm" => "audio/pcm", _ => "audio/mpeg"
        });
        return HttpSpeechAudio.Take(upstream, Id, HttpSpeechAudio.Headers(upstream, key), format);

        string? Text(string name) => body.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct); // Existing gateway SSE framing for a binary upstream response.

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 })
            throw new ProviderRequestException("Expected one nonempty audio file.");
        return _transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true);
    }
}
