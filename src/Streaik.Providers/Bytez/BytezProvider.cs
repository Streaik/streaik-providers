using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class BytezRegistration
{
    public static IServiceCollection AddBytez(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BytezProvider.Id, "https://api.bytez.com/models/v2/");
        PublicMediaDelivery.AddClient(services, BytezProvider.Assets);
        return services.AddProvider<BytezProvider>(BytezProvider.Id);
    }
}

internal sealed class BytezProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "openai/v1/"), INativeChatOptionsProvider,
      IImageProvider, IStreamingImagesProvider, ISpeechProvider, IVideoProvider
{
    internal const string Id = "bytez";
    internal const string Assets = "bytez-assets";
    private const int ImageLimit = 25 * 1024 * 1024;
    private const int AudioLimit = 25 * 1024 * 1024;
    private const int VideoLimit = 64 * 1024 * 1024;

    private static readonly HashSet<string> InferenceFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "text", "prompt", "input", "stream" };
    private static readonly HashSet<string> ImageFields = new(InferenceFields, StringComparer.OrdinalIgnoreCase)
        { "n", "size", "seed", "aspect_ratio", "aspectRatio", "files", "image", "images", "mask", "partial_images", "response_format" };
    private static readonly HashSet<string> SpeechFields = new(InferenceFields, StringComparer.OrdinalIgnoreCase)
        { "voice", "instructions", "speed", "language", "response_format", "stream_format" };

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    protected override Action<HttpRequestHeaders> ChatAuth() => headers => headers.Authorization = new("Key", ApiKey());

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageFields);
        var (raw, output) = await InferAsync(request.Model, request.Prompt, options, headers, ct);
        var (data, mime) = await DownloadAsync(output, "image/png", ImageLimit, ct);
        var warnings = new List<object>();
        if (request.N is not null) warnings.Add(Unsupported("n"));
        if (!string.IsNullOrWhiteSpace(request.Size)) warnings.Add(Unsupported("size"));
        if (request.AdditionalProperties?.ContainsKey("seed") == true) warnings.Add(Unsupported("seed"));
        if (request.AdditionalProperties?.ContainsKey("aspect_ratio") == true) warnings.Add(Unsupported("aspectRatio"));
        return new() { Created = created, Data = [new() { B64Json = data }], OutputFormat = mime == "image/svg+xml" ? "svg" : mime[6..],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(raw), Json),
                ["warnings"] = JsonSerializer.SerializeToElement(warnings, Json) } };
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeMediaOptions.CompletedImage(await GenerateImageAsync(request, headers, ct), edit: false);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Bytez supports text-to-image generation only.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Bytez supports text-to-image generation only.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.StreamFormat == "sse") throw new ProviderRequestException("Bytez does not offer native speech streaming.", 422);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields);
        var (raw, output) = await InferAsync(request.Model, request.Input, options, headers, ct);
        var (data, mime) = await DownloadAsync(output, "audio/mpeg", AudioLimit, ct);
        var audio = new ByteArrayContent(Convert.FromBase64String(data));
        audio.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(audio, Metadata(raw));
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var warnings = new List<object>();
        if (request.Image is not null) warnings.Add(Unsupported("image"));
        if (request.Fps is not null) warnings.Add(Unsupported("fps"));
        if (request.N is not null) warnings.Add(Unsupported("n"));
        if (request.Seed is not null) warnings.Add(Unsupported("seed"));
        if (request.Duration is not null) warnings.Add(Unsupported("duration"));
        if (!string.IsNullOrWhiteSpace(request.Resolution)) warnings.Add(Unsupported("resolution"));
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) warnings.Add(Unsupported("aspectRatio"));
        if (request.GenerateAudio is not null) warnings.Add(Unsupported("generateAudio"));
        if (request.FrameImages?.Any() == true) warnings.Add(Unsupported("frameImages"));
        if (request.InputReferences?.Any() == true) warnings.Add(Unsupported("inputReferences"));

        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, InferenceFields);
        var (raw, output) = await InferAsync(request.Model, request.Prompt, options, headers, ct);
        // The gateway protects this adapter-local reference before returning it to a caller.
        var operation = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoAsset(output, request.Model), Json));
        return new() { Operation = operation, Warnings = warnings, ProviderMetadata = Metadata(raw),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        VideoAsset asset;
        try { asset = JsonSerializer.Deserialize<VideoAsset>(Base64Url.DecodeFromChars(operation), Json) ?? throw new JsonException(); }
        catch (Exception error) when (error is FormatException or JsonException)
        { throw new ProviderRequestException("Invalid Bytez video operation."); }
        var (data, mime) = await DownloadAsync(asset.Url, "video/mp4", VideoLimit, ct);
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
            ProviderMetadata = Metadata(new { url = asset.Url }), Response = new() { ModelId = asset.Model, Timestamp = DateTime.UtcNow } };
    }

    private async Task<(JsonElement Raw, string Output)> InferAsync(string model, string? text, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Bytez requires text input.");
        // IDs are paths under the fixed inference base, not arbitrary URLs or traversal segments.
        if (string.IsNullOrEmpty(model) || model.Split('/').Any(segment => segment is "" or "." or ".."
            || segment.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))))
            throw new ProviderRequestException("Invalid Bytez model ID.");
        payload["text"] = JsonSerializer.SerializeToElement(text);
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, model, payload, ChatAuth(), headers, Json, ct);
        if (Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new IOException("Bytez reported an inference error.");
        var output = String(raw, "output") ?? throw new JsonException("Bytez did not return an asset URL.");
        _ = PublicMediaDelivery.RequirePublicHttpsUri(output);
        return (raw, output);
    }

    private async Task<(string Data, string Mime)> DownloadAsync(string output, string defaultMime, int limit, CancellationToken ct)
    {
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(output);
        var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        var fallback = (defaultMime, extension) switch
        {
            ("image/png", ".jpg" or ".jpeg") => "image/jpeg",
            ("image/png", ".webp" or ".gif" or ".avif" or ".bmp") => $"image/{extension[1..]}",
            ("audio/mpeg", ".wav" or ".ogg" or ".opus" or ".flac" or ".aac" or ".webm") => $"audio/{extension[1..]}",
            ("audio/mpeg", ".m4a" or ".mp4") => "audio/mp4",
            ("video/mp4", ".webm") => "video/webm",
            ("video/mp4", ".mov") => "video/quicktime",
            ("video/mp4", ".mkv") => "video/x-matroska",
            ("video/mp4", ".avi") => "video/x-msvideo",
            _ => defaultMime
        };
        using var delivery = CreateClient(Assets);
        var result = await PublicMediaDelivery.DownloadAsync(delivery, output, fallback, limit, ct);
        return result.Data.Length == 0 ? throw new IOException("Bytez returned an empty asset.") : result;
    }

    private static Dictionary<string, JsonElement> Metadata<T>(T raw) => NativeMediaOptions.Metadata(Id, raw);
    private static object Unsupported(string feature) => new { type = "unsupported", feature };
    private sealed record VideoAsset(string Url, string Model);
}
