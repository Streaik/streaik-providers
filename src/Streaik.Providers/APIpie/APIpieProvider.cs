using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.APIpie;

public static class APIpieRegistration
{
    public static IServiceCollection AddAPIpie(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, APIpieProvider.Id, "https://apipie.ai/");
        PublicMediaDelivery.AddClient(services, APIpieProvider.Assets);
        return services.AddProvider<APIpieProvider>(APIpieProvider.Id);
    }
}

internal sealed class APIpieProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), INativeChatOptionsProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider, ISpeechProvider, IChatAudioRoutingProvider,
      ITranscriptionProvider, INativeAudioTranscriptionProvider, IStreamingTranscriptionProvider
{
    internal const string Id = "apipie";
    internal const string Assets = "apipie-media";
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "quality", "image", "images", "mask", "stream", "partial_images", "response_format" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "speed", "instructions", "stream", "stream_format", "response_format", "responseFormat" };
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is null or "model" or "language") model.Type = GuessType(model.Id);
            yield return model;
        }
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(GuessType(model) == "image");
    public bool IsSpeechModel(string model) => GuessType(model) == "speech";
    public bool IsTranscriptionModel(string model) => GuessType(model) == "transcription";

    private static string GuessType(string model)
    {
        var id = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (id.Contains("whisper") || id.Contains("transcribe") || id.StartsWith("stt")) return "transcription";
        if (id.StartsWith("tts") || id.Contains("-tts") || id.Contains("text-to-speech")) return "speech";
        if (id.StartsWith("dall-e") || id.StartsWith("gpt-image") || id.StartsWith("flux") || id.StartsWith("stable-diffusion")
            || id.StartsWith("sdxl") || id.StartsWith("imagen") || id.StartsWith("recraft")) return "image";
        return "language";
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        var image = ScopedImage(request.AdditionalProperties);
        return SendImageAsync(request.Model, request.Prompt, request.N, request.Size, request.Quality, request.Style, image, options, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.N is > 1 || request.Mask is not null || request.MaskFile is not null
            || (request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0) != 1)
            throw new ProviderRequestException("APIpie edits require a single source image, one output, and no mask.", 422);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        using var client = CreateClient();
        using var upload = new MultipartFormDataContent();
        string image;
        if (request.ImageFiles is [var file])
        {
            AddFile(upload, "file", file);
            image = await UploadAsync(client, upload, headers, ct);
        }
        else if (request.Images is [{ ImageUrl: { Length: > 0 } url }])
        {
            if (IsImageUrl(url)) image = url;
            else
            {
                AddDataImage(upload, "file", url.StartsWith("data:", StringComparison.Ordinal) ? url : "data:image/png;base64," + url);
                image = await UploadAsync(client, upload, headers, ct);
            }
        }
        else throw new ProviderRequestException("APIpie does not support image file IDs.", 422);
        return await SendImageAsync(request.Model, request.Prompt, request.N, request.Size, request.Quality, null, image, options, headers, ct);
    }

    private static bool IsImageUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http" && string.IsNullOrEmpty(uri.UserInfo);

    private static string? ScopedImage(Dictionary<string, JsonElement>? options)
    {
        var native = NativeMediaOptions.Read(Id, options, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (!native.TryGetValue("image", out var value)) return null;
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } url && IsImageUrl(url)) return url;
        throw new ProviderRequestException("APIpie's image option must be an HTTP(S) URL.");
    }

    private async Task<string> UploadAsync(HttpClient client, MultipartFormDataContent form, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await JsonAsync<JsonElement>(client, HttpMethod.Post, "urlshare", form, "Bearer", ApiKey(), headers, ct);
        return String(result, "url") is { } url && IsImageUrl(url) ? url : throw new JsonException("APIpie returned no image upload URL.");
    }

    private async Task<OpenAIImagesResponse> SendImageAsync(string model, string prompt, int? count, string? size, string? quality, string? style,
        string? image, Dictionary<string, JsonElement> options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (count is > 1) throw new ProviderRequestException("APIpie only supports one image per request.", 422);
        var body = ToObject(options);
        body["model"] = model;
        body["prompt"] = prompt;
        body["n"] = count ?? 1;
        body["response_format"] = "b64_json";
        if (size is not null) body["size"] = size;
        if (quality is not null) body["quality"] = quality;
        if (style is not null) body["style"] = style;
        if (image is not null) body["image"] = image;
        using var client = CreateClient();
        var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, "v1/images/generations",
            JsonContent.Create(body, options: Json), "Bearer", ApiKey(), headers, ct);
        return CompatibleImageGeneration.ReadResult(raw, Id, "png");
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        yield return await CompatibleImageGeneration.CompleteAsStreamAsync(delivery, await GenerateImageAsync(request, headers, ct), false, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        yield return await CompatibleImageGeneration.CompleteAsStreamAsync(delivery, await EditImageAsync(request, headers, ct), true, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        var body = ToObject(options);
        body["model"] = request.Model;
        body["input"] = request.Input;
        body["voice"] = request.Voice ?? "alloy";
        body["provider"] ??= "openai";
        body["response_format"] = request.ResponseFormat ?? "mp3";
        if (request.Instructions is not null) body["instructions"] = request.Instructions;
        if (request.Speed is { } speed) body["speed"] = speed;
        if (request.StreamFormat is { } streamFormat) body["stream_format"] = streamFormat;
        using var client = CreateClient();
        return await SendAsync(client, HttpMethod.Post, "v1/audio/speech", JsonContent.Create(body, options: Json), "Bearer", ApiKey(), headers, ct);
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => _transcription.StreamAsync(request, headers, ct);
}
