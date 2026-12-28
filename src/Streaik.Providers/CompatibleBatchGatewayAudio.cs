using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal abstract class CompatibleBatchGatewayAudio(IHttpClientFactory clients, IProviderCredentials credentials, string id,
    string messagesPath = "messages", string? defaultSpeechFormat = null)
    : CompatibleGatewayAudio(clients, credentials, id, preserveBatchTranscriptDetails: true), IMessagesProvider, IStreamingSpeechEventsProvider
{
    protected BearerTextEndpoints Text { get; } = new(clients, credentials, id, messagesPath: messagesPath,
        defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Text.StreamMessageAsync(request, headers, ct);

    protected override bool AdaptBatchTranscriptToStream => true;

    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        if (body.GetValueOrDefault("voice") is not { ValueKind: JsonValueKind.String } voice || string.IsNullOrWhiteSpace(voice.GetString()))
            throw new ProviderRequestException("Speech requires a voice.");
        foreach (var name in body.Keys.Where(name => name.Equals("stream", StringComparison.OrdinalIgnoreCase)
            || name.Equals("streaming", StringComparison.OrdinalIgnoreCase)).ToArray()) body.Remove(name);
        if (defaultSpeechFormat is not null) body.TryAdd("response_format", JsonSerializer.SerializeToElement(defaultSpeechFormat));
    }

    public override async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = NativeMediaOptions.Read(ProviderId, request.AdditionalProperties, new HashSet<string>(), legacyMetadata: true);
        using var upstream = await base.SpeakAsync(request, headers, ct);
        var content = upstream.Content;
        if (content.Headers.ContentType?.MediaType is null or "application/octet-stream")
        {
            var format = request.ResponseFormat ?? NativeMediaOptions.StringOption(options, "response_format");
            content.Headers.ContentType = new(SpeechWire.Format(format) switch
            {
                "mp3" => "audio/mpeg", "wav" or "wave" => "audio/wav", "aac" => "audio/aac", "opus" => "audio/opus",
                "flac" => "audio/flac", "ogg" => "audio/ogg", "pcm" => "audio/pcm", _ => "application/octet-stream"
            });
        }
        var key = ApiKey();
        var response = new SpeechProviderResponse(content, NativeMediaOptions.Metadata(ProviderId, new
        {
            statusCode = (int)upstream.StatusCode, contentType = content.Headers.ContentType?.MediaType, contentLength = content.Headers.ContentLength,
            headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(field => !field.Value.Contains(key, StringComparison.Ordinal)).ToDictionary()
        }));
        upstream.Content = null;
        return response;
    }

    // Both upstreams return binary audio; expose the completed response once on the existing SSE surface.
    public async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = await SpeakAsync(request, headers, ct);
        using var audio = await response.Content.ReadAsStreamAsync(ct);
        var data = await BoundedBase64Async(audio, 25 * 1024 * 1024, ct);
        if (data.Length == 0) throw new IOException("The provider returned empty speech audio.");
        yield return new SpeechStreamStartPart();
        yield return new SpeechAudioPart { Audio = data };
        yield return new SpeechFinishPart { ProviderMetadata = (response as SpeechProviderResponse)?.ProviderMetadata };
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("This provider supports OpenAI speech SSE only.", 422);

    protected override string? ReadModelType(JsonElement row)
    {
        var type = String(row, "type") ?? String(row, "model_type");
        return type?.ToLowerInvariant() switch
        {
            "tts" or "text-to-speech" or "text_to_speech" => "speech",
            "stt" or "asr" or "speech-to-text" or "speech_to_text" => "transcription",
            "embeddings" => "embedding", "rerank" or "reranker" => "reranking",
            "image_generation" or "text-to-image" or "text_to_image" => "image",
            "chat" or "text" => "language", var other => other
        };
    }

    protected override Dictionary<string, string?> EmbeddingResponseHeaders(Dictionary<string, string?> headers)
    {
        var key = ApiKey();
        return base.EmbeddingResponseHeaders(headers).Where(pair => pair.Value is not null && !pair.Value.Contains(key, StringComparison.Ordinal)).ToDictionary();
    }
}
