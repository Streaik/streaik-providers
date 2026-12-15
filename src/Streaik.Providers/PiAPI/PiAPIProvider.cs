using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PiAPIRegistration
{
    public static IServiceCollection AddPiAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PiAPIProvider.Id, "https://api.piapi.ai/");
        PublicMediaDelivery.AddClient(services, PiAPIProvider.Assets);
        return services.AddProvider<PiAPIProvider>(PiAPIProvider.Id);
    }
}

internal sealed partial class PiAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), INativeChatOptionsProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider, IVideoProvider
{
    internal const string Id = "piapi";
    internal const string Assets = "piapi-assets";

    protected override bool AcceptChatOptionEnvelopes => true;
    protected override Action<HttpRequestHeaders> ChatAuth() => Authenticate(ApiKey());

    private static Action<HttpRequestHeaders> Authenticate(string key) => headers =>
    {
        headers.Authorization = new("Bearer", key);
        headers.Add("X-API-Key", key);
    };

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, CompatiblePath("models"), Authenticate(key), ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            var type = Classify(model.Id, model.Type);
            if (type is null) continue;
            model.Type = type;
            yield return model;
        }
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(Classify(model) == "image");
    public bool IsSpeechModel(string model) => Classify(model) == "speech";
    public bool IsTranscriptionModel(string model) => false;

    private static string? Classify(string model, string? declared = null)
    {
        var id = model.ToLowerInvariant();
        bool Has(params string[] terms) => terms.Any(term => id.Contains(term, StringComparison.Ordinal));
        switch (declared?.ToLowerInvariant())
        {
            case "language" or "chat" or "text": return "language";
            case "image" or "video" or "speech": return declared.ToLowerInvariant();
            case "tts" or "text-to-speech": return "speech";
            case "embedding" or "transcription" or "reranking" or "realtime": return null;
        }
        if (Has("whisper", "transcribe", "-asr", "speech-to-text", "embedding", "embed", "bge-", "rerank", "realtime", "-live")
            || Has("voxtral") && !Has("tts")) return null;
        if (Has("tts", "text-to-speech", "cartesia", "orpheus", "kokoro", "chatterbox", "f5-tts", "f5tts")) return "speech";
        if (Has("sora", "seedance", "veo", "wan-", "wan2", "wan3", "kling", "pixverse", "runway", "hailuo", "luma", "dream-machine", "t2v", "i2v", "r2v", "video")) return "video";
        if (Has("image", "flux", "midjourney", "stable-diffusion", "sdxl", "sd3.5", "dall-e", "dalle", "imagen", "ideogram", "riverflow",
            "kandinsky", "dreamshaper", "bria", "seedream", "recraft", "hidream", "upscale")) return "image";
        return declared == "audio" ? null : "language";
    }
}
