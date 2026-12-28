using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SudoRouterRegistration
{
    public static IServiceCollection AddSudoRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SudoRouterProvider.Id, "https://api.sudorouter.ai/v1/");
        PublicMediaDelivery.AddClient(services, SudoRouterProvider.Assets);
        return services.AddProvider<SudoRouterProvider>(SudoRouterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class SudoRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true), IImageProvider, IStreamingImagesProvider,
      IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IVideoProvider
{
    internal const string Id = "sudorouter", Assets = "sudorouter-assets";
    protected override bool AcceptChatOptionEnvelopes => true;

    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, legacyMetadata: true, sanitizeResponseMetadata: true,
        preserveJsonMultipart: true, acceptPlainText: true, acceptSubtitles: true,
        transcriptText: body => string.Join(" ", Array(Property(body, "segments")).Select(segment => String(segment, "text"))));

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
            if (model.Type != "embedding") yield return model;
    }

    protected override string ReadModelType(JsonElement row) => (String(row, "type") ?? String(row, "model_type"))?.ToLowerInvariant() switch
    {
        "language" or "chat" or "text" or "llm" => "language",
        "image" or "image_generation" or "text-to-image" => "image",
        "video" or "video_generation" or "text-to-video" => "video",
        "speech" or "tts" or "text-to-speech" => "speech",
        "transcription" or "asr" or "stt" or "speech-to-text" => "transcription",
        "embedding" or "embeddings" => "embedding",
        _ => GuessType(String(row, "id") ?? "")
    };

    internal static string GuessType(string model)
    {
        var id = model.ToLowerInvariant();
        if (Has("whisper", "transcrib", "transcription", "-asr", "speech-to-text") || Has("voxtral") && !Has("tts")) return "transcription";
        if (Has("tts", "text-to-speech", "cartesia", "orpheus", "kokoro", "chatterbox")) return "speech";
        if (Has("embed", "bge-m3", "bge-multilingual")) return "embedding";
        if (Has("sora", "seedance", "veo-", "wan-", "wan2", "wan3", "kling", "pixverse", "runway", "hailuo", "t2v", "i2v", "r2v", "video")) return "video";
        if (Has("image", "flux", "stable-diffusion", "sdxl", "sd3.5", "dall-e", "dalle", "imagen", "ideogram", "riverflow",
                "kandinsky", "dreamshaper", "bria", "seedream", "recraft", "hidream", "upscale")) return "image";
        return "language";

        bool Has(params string[] values) => values.Any(value => id.Contains(value, StringComparison.Ordinal));
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        RemoveFields(fields, "stream", "stream_format");
        return SpeechWire.SendAsync(CreateClient(), Id, fields, Bearer(key), headers, SpeechWire.Format(request.ResponseFormat), false, ct,
            responseHeaders: response => NativeHttp.SafeResponseMetadataHeaders(response)
                .Where(field => !field.Value.Contains(key, StringComparison.Ordinal)).ToDictionary());
    }

    // SudoRouter returns binary audio; the gateway frames that response when OpenAI SSE is requested.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    private static void RemoveFields(Dictionary<string, JsonElement> fields, params string[] names)
    {
        foreach (var name in fields.Keys.Where(name => names.Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray()) fields.Remove(name);
    }
}
