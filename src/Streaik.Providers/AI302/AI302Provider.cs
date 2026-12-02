using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AI302ProviderRegistration
{
    public static IServiceCollection AddAI302(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "ai302", "https://api.302.ai/");
        PublicMediaDelivery.AddClient(services, "ai302-assets");
        return services.AddProvider<AI302Provider>("ai302", "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class AI302Provider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", "v1/"), IImageModelRoutingProvider, IStreamingImagesProvider,
      IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider, IVideoProvider
{
    private const string Id = "ai302";
    private const string Assets = "ai302-assets";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is "model" or "other") model.Type = InferType(model.Id);
            yield return model;
        }
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(InferType(model) == "image");
    public bool IsSpeechModel(string model) => InferType(model) == "speech";
    public bool IsTranscriptionModel(string model) => InferType(model) == "transcription";

    private static string InferType(string model)
    {
        if (Has("whisper", "transcrib", "transcription", "speech-to-text")) return "transcription";
        if (Has("tts", "text-to-speech", "eleven_multilingual", "eleven_flash", "eleven_turbo")) return "speech";
        if (Has("video", "sora-", "veo-", "seedance", "kling", "vidu", "hailuo")) return "video";
        if (Has("gpt-image", "dall-e", "flux", "seedream", "imagen", "midjourney", "nano-banana", "qwen-image", "image-preview")) return "image";
        return "language";

        bool Has(params string[] parts) => parts.Any(part => model.Contains(part, StringComparison.OrdinalIgnoreCase));
    }

    private static string ImageInput(string value, string? mediaType = null) => value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
        || Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
        ? value : $"data:{mediaType ?? "image/png"};base64,{value}";

    private static Dictionary<string, JsonElement> Metadata(JsonElement raw, string key, params string[] omit)
    {
        var safe = ToObject(NativeMediaOptions.SafeResult(raw, key));
        foreach (var field in omit) safe.Remove(field);
        // Strip private query strings in nested asset references, without rewriting other JSON values.
        StripAssetQueries(safe);
        return NativeMediaOptions.Metadata(Id, safe);

        static void StripAssetQueries(System.Text.Json.Nodes.JsonNode node)
        {
            if (node is System.Text.Json.Nodes.JsonObject obj)
                foreach (var (name, value) in obj.ToArray())
                {
                    if (name is "video_url" or "download_url" or "audio_url" or "image_url" or "url"
                        && value is System.Text.Json.Nodes.JsonValue scalar && scalar.TryGetValue<string>(out var url)
                        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                        obj[name] = uri.GetLeftPart(UriPartial.Path);
                    else if (value is not null) StripAssetQueries(value);
                }
            else if (node is System.Text.Json.Nodes.JsonArray array)
                foreach (var item in array)
                    if (item is not null) StripAssetQueries(item);
        }
    }
}
