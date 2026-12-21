using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.JouleCloud;

public static class JouleCloudRegistration
{
    public static IServiceCollection AddJouleCloud(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, JouleCloudProvider.Id, "https://api.greenjoules.cloud/v1/");
        PublicMediaDelivery.AddClient(services, JouleCloudProvider.Assets);
        return services.AddProvider<JouleCloudProvider>(JouleCloudProvider.Id);
    }
}

internal sealed class JouleCloudProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IImageProvider, IStreamingImagesProvider,
      ISpeechProvider, ITranscriptionProvider, IRawAudioTranscriptionProvider, INativeChatOptionsProvider
{
    internal const string Id = "joulecloud", Assets = "joulecloud-assets";
    private static readonly HashSet<string> SpeechOverrides = new(StringComparer.Ordinal) { "voice", "response_format", "speed", "instructions" };
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, sanitizeResponseMetadata: true, legacyMetadata: true,
        acceptPlainText: true, acceptSubtitles: true, parseSubRip: true);

    public bool UsesScopedChatOptions => true;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var catalog = await FetchModelsAsync(ApiKey(), ct);
        var seen = new HashSet<(string, string)>();
        foreach (var item in Array(Property(catalog, "data")))
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "id") is not { } native || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var model = native.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase) ? native[(Id.Length + 1)..] : native;
            if (string.IsNullOrWhiteSpace(model)) continue;
            var type = (String(item, "type") ?? String(item, "task"))?.ToLowerInvariant() switch
            {
                "image" or "image-generation" or "text-to-image" => "image",
                "speech" or "tts" or "text-to-speech" => "speech",
                "transcription" or "stt" or "asr" or "speech-to-text" => "transcription",
                "embedding" or "embeddings" => "embedding",
                "language" or "chat" or "text-generation" => "language",
                _ => "model"
            };
            if (model == "auto" && type == "model") type = "language";
            if (!seen.Add((model, type))) continue;
            yield return new() { Id = model, Name = String(item, "display_name") ?? String(item, "name") ?? model,
                OwnedBy = String(item, "owned_by") ?? "JouleCloud", Description = String(item, "description"),
                Created = ProviderModelJson.ReadCreated(item), Type = type, ContextWindow = ReadContextWindow(item), MaxTokens = ReadMaxTokens(item) };
        }
        if (!seen.Contains(("auto", "language"))) yield return new() { Id = "auto", Name = "auto", OwnedBy = "JouleCloud", Type = "language" };
    }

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
        => throw new ProviderRequestException("JouleCloud supports text-to-image generation, not image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("JouleCloud supports text-to-image generation, not image editing.", 422);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.StreamFormat == "sse") throw new ProviderRequestException("JouleCloud speech returns binary audio, not SSE.", 422);
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOverrides);
        foreach (var field in payload.Keys.Where(name => name.Equals("stream_format", StringComparison.OrdinalIgnoreCase)
            || name.Equals("stream", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(field);
        var format = SpeechWire.Format(payload.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } value ? value.GetString() : null);
        return SpeechWire.SendAsync(CreateClient(), Id, payload, ChatAuth(), headers, format, sse: false, ct);
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("JouleCloud does not support streaming file transcription.", 422);
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 })
            throw new ProviderRequestException("Transcription requires one nonempty audio file.");
        return transcription.NativeAsync(model, request, headers, ct, bracketArrays: true);
    }
}
