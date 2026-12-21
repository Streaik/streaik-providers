using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LibertAIProviderRegistration
{
    public static IServiceCollection AddLibertAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LibertAIProvider.Id, "https://api.libertai.io/v1/");
        PublicMediaDelivery.AddClient(services, LibertAIProvider.Assets);
        return services.AddProvider<LibertAIProvider>(LibertAIProvider.Id);
    }
}

internal sealed class LibertAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), INativeChatOptionsProvider, IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider
{
    internal const string Id = "libertai", Assets = "libertai-assets";
    private static readonly HashSet<string> SpeechOptions = new(StringComparer.Ordinal) { "voice", "speed" };
    public bool UsesScopedChatOptions => true;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override string? ReadModelType(JsonElement model) => base.ReadModelType(model)?.Trim().ToLowerInvariant() switch
    {
        "image-generation" or "image_generation" or "text-to-image" => "image",
        "speech-generation" or "speech_generation" or "text_to_speech" => "speech",
        "embedding-generation" or "text-embedding" => "embedding",
        var type => type
    };

    protected override async Task<(JsonElement Body, Dictionary<string, string?> Headers)> SendEmbeddingAsync(HttpClient client,
        Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (result, upstream) = await base.SendEmbeddingAsync(client, body, headers, ct);
        return (NativeMediaOptions.SafeResult(result, ApiKey()), upstream);
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("LibertAI requires an image prompt.");
        if (request.N is < 1 or > 4) throw new ProviderRequestException("LibertAI image count must be between 1 and 4.");

        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, ApiKey(), request, headers, ct);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("LibertAI does not support image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("LibertAI does not support image editing.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 8192)
            throw new ProviderRequestException("LibertAI speech requires between 1 and 8,192 characters.");
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOptions);
        if (request.Voice is { } voice) NativeMediaOptions.Set(payload, "voice", voice);
        if (request.Speed is { } rate) NativeMediaOptions.Set(payload, "speed", rate);
        if (!string.IsNullOrWhiteSpace(request.ResponseFormat) && !request.ResponseFormat.Equals("wav", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("LibertAI supports only WAV speech output.", 422);
        if (payload.TryGetValue("speed", out var speed) && speed.ValueKind != JsonValueKind.Null
            && (speed.ValueKind != JsonValueKind.Number || !speed.TryGetDouble(out var value) || value is not (>= 0.25 and <= 4)))
            throw new ProviderRequestException("LibertAI speech speed must be between 0.25 and 4.0.");

        foreach (var field in payload.Keys.Where(name => name.Equals("instructions", StringComparison.OrdinalIgnoreCase)
            || name.Equals("stream_format", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(field);
        NativeMediaOptions.Set(payload, "response_format", "wav");

        var key = ApiKey();
        var response = await SpeechWire.SendAsync(CreateClient(), Id, payload, Bearer(key), headers, "wav", false, ct,
            responseMetadata: upstream => new()
            {
                [Id] = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(new
                {
                    status_code = (int)upstream.StatusCode,
                    content_type = upstream.Content.Headers.ContentType?.MediaType,
                    content_length = upstream.Content.Headers.ContentLength,
                    headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
                }, Json), key)
            });
        if (response.Content.Headers.ContentLength != 0) return response;
        response.Dispose();
        throw new IOException("LibertAI returned empty audio.");
    }

    // The upstream returns WAV, not SSE. The gateway applies the client protocol framing.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);
}
