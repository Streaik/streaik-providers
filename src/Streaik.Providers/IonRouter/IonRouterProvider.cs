using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.IonRouter;

public static class IonRouterRegistration
{
    public static IServiceCollection AddIonRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, IonRouterProvider.Id, "https://api.ionrouter.io/v1/");
        PublicMediaDelivery.AddClient(services, IonRouterProvider.Assets);
        return services.AddProvider<IonRouterProvider>(IonRouterProvider.Id);
    }
}

internal sealed partial class IonRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider
{
    internal const string Id = "ionrouter", Assets = "ionrouter-assets";
    private static readonly HashSet<string> SpeechOptions = new(StringComparer.Ordinal) { "voice", "speed", "response_format" };

    protected override bool AcceptChatOptionEnvelopes => true;

    protected override string ReadModelType(JsonElement model)
    {
        var type = String(model, "type") ?? String(model, "modality") ?? String(model, "task");
        return type?.Trim().ToLowerInvariant().Replace('_', '-') switch
        {
            "image" or "image-generation" or "text-to-image" => "image",
            "speech" or "speech-generation" or "tts" or "text-to-speech" => "speech",
            "language" or "llm" or "chat" or "chat-completion" or "chat-completions" or "text-generation" => "language",
            _ => ModelTypeFromName(String(model, "id") ?? "")
        };
    }

    internal async Task<string> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        try
        {
            await foreach (var entry in ListModelsAsync(ct))
                if (entry.Id == model) return entry.Type ?? "language";
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or JsonException or OperationCanceledException)
        {
            // Catalog access is not a prerequisite for using an explicitly qualified model.
        }
        return ModelTypeFromName(model);
    }

    private static string ModelTypeFromName(string id)
    {
        var name = id[(id.LastIndexOf('/') + 1)..];
        if (SpeechModel().IsMatch(name)) return "speech";
        return ImageModel().IsMatch(name) ? "image" : "language";
    }

    [GeneratedRegex("(?:^|[-_.])(?:dia|tts|kokoro|orpheus|chatterbox)(?:[-_.]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpeechModel();
    [GeneratedRegex("(?:^|[-_.])(?:flux|sdxl|stable-diffusion|imagen|image)(?:[0-9]*[-_.]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImageModel();

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("IonRouter requires an image prompt.");
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        var aspect = Take(payload, "aspect_ratio");
        var dimensions = ParseDimensions(request.Size) ?? InferDimensions(aspect.ValueKind == JsonValueKind.String ? aspect.GetString() : null);
        foreach (var field in new[] { "size", "n", "stream", "partial_images", "response_format", "files", "images", "mask" }) Take(payload, field);
        if (dimensions is { } size)
        {
            NativeMediaOptions.Set(payload, "width", size.Width);
            NativeMediaOptions.Set(payload, "height", size.Height);
        }

        var explicitUrl = request.ResponseFormat == "url" && request.Stream != true;
        if (request.ResponseFormat is not null)
            NativeMediaOptions.Set(payload, "response_format", explicitUrl ? "url" : "b64_json");
        using var client = CreateClient();
        var key = ApiKey();
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "images/generations", payload, Bearer(key), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, "png", wrapProviderMetadata: true);
        if (!explicitUrl)
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        if (request.N is > 1)
            (result.AdditionalProperties ??= [])["warnings"] = JsonSerializer.SerializeToElement(new[]
            {
                new { type = "unsupported", feature = "n", details = "IonRouter generates one image per request." }
            }, Json);
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("IonRouter does not support image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.Stream = true;
        return CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("IonRouter does not support image editing.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("IonRouter requires speech input.");
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOptions);
        foreach (var field in new[] { "stream_format", "stream", "instructions", "language" }) Take(payload, field);
        if (request.Voice is { } voice) NativeMediaOptions.Set(payload, "voice", voice);
        if (request.Speed is { } speed) NativeMediaOptions.Set(payload, "speed", speed);
        var format = request.ResponseFormat;
        if (format is null && payload.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } nativeFormat)
            format = nativeFormat.GetString();
        if (!string.IsNullOrWhiteSpace(format)) NativeMediaOptions.Set(payload, "response_format", SpeechWire.Format(format));

        var auth = Bearer(ApiKey());
        var response = await SpeechWire.SendAsync(CreateClient(), Id, payload, outbound =>
        {
            auth(outbound);
            outbound.Accept.ParseAdd("audio/*");
        }, headers, SpeechWire.Format(format ?? "wav"), false, ct);
        if (response.Content.Headers.ContentLength != 0 && response.Content.Headers.ContentType?.MediaType is { } mime
            && (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || mime == "application/octet-stream")) return response;
        response.Dispose();
        throw new IOException("IonRouter did not return audio.");
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    private static JsonElement Take(Dictionary<string, JsonElement> payload, string key)
    {
        var result = payload.GetValueOrDefault(key);
        foreach (var name in payload.Keys.Where(name => name.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(name);
        return result;
    }

    private static (int Width, int Height)? ParseDimensions(string? size)
        => size?.Split(['x', 'X', ':'], StringSplitOptions.TrimEntries) is [var w, var h]
            && int.TryParse(w, CultureInfo.InvariantCulture, out var width) && width > 0
            && int.TryParse(h, CultureInfo.InvariantCulture, out var height) && height > 0 ? (width, height) : null;

    private static (int Width, int Height)? InferDimensions(string? aspect)
    {
        if (aspect?.Split(':') is not [var w, var h]
            || !double.TryParse(w, CultureInfo.InvariantCulture, out var width) || !double.IsFinite(width) || width <= 0
            || !double.TryParse(h, CultureInfo.InvariantCulture, out var height) || !double.IsFinite(height) || height <= 0) return null;
        var ratio = width / height;
        var matchingHeight = Math.Round(1920 / ratio);
        if (matchingHeight is >= 1024 and <= 1080) return (1920, (int)matchingHeight);
        var matchingWidth = Math.Round(1080 * ratio);
        return matchingWidth is >= 1024 and <= 1920 ? ((int)matchingWidth, 1080) : null;
    }
}
