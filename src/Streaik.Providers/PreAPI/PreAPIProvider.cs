using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PreAPIRegistration
{
    public static IServiceCollection AddPreAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PreAPIProvider.Id, "https://api.preapi.net/v1/");
        PublicMediaDelivery.AddClient(services, PreAPIProvider.Assets);
        services.AddDataProtection();
        return services.AddProvider<PreAPIProvider>(PreAPIProvider.Id);
    }
}

internal sealed class PreAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials, IDataProtectionProvider protection)
    : IModelListingProvider, IImageProvider, ISpeechProvider, IVideoProvider
{
    internal const string Id = "preapi";
    internal const string Assets = "preapi-assets";
    private const int ImageLimit = 16 * 1024 * 1024;
    private const string OperationPrefix = "pa2_";
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "size", "n", "response_format", "stream", "partial_images", "mask", "files", "images" };
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "prompt", "response_format", "stream_format", "stream" };
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "fps", "stream", "operation" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        foreach (var model in Array(Property(raw, "data")))
            if (String(model, "slug") is { Length: > 0 } slug && !string.IsNullOrWhiteSpace(slug))
                yield return new() { Id = slug, Name = String(model, "name") ?? slug, OwnedBy = "preapi.net",
                    Description = String(model, "description"), Type = String(model, "output_type")?.Trim().ToLowerInvariant() switch
                    { "image" => "image", "video" => "video", "audio" => "speech", _ => "language" } };
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, null, false, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        string? image = null;
        if (request.ImageFiles?.FirstOrDefault() is { } file)
        {
            var mime = MediaTypeHeaderValue.TryParse(file.ContentType, out var type) ? type.MediaType : null;
            if (mime?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
                throw new ProviderRequestException("PreAPI requires an image attachment.", 415);
            await using var content = file.OpenReadStream();
            image = $"data:{mime};base64,{await BoundedBase64Async(content, ImageLimit, ct)}";
        }
        else if (request.Images?.FirstOrDefault() is { } reference)
        {
            image = reference.ImageUrl;
            if (image?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) != true
                && !(Uri.TryCreate(image, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0))
                throw new ProviderRequestException("PreAPI requires an image URL or image upload.", 422);
        }
        return await ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties,
            image, request.Mask is not null || request.MaskFile is not null, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, int? n,
        Dictionary<string, JsonElement>? options, string? image, bool mask, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var input = NativeMediaOptions.Read(Id, options, ImageFields);
        var warnings = new List<object>();
        if (n is > 1) warnings.Add(Unsupported("n"));
        if (mask) warnings.Add(Unsupported("mask"));
        if (!string.IsNullOrWhiteSpace(size))
        {
            var parts = size.Split(['x', 'X'], StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width) && width > 0
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var height) && height > 0)
            {
                NativeMediaOptions.Set(input, "width", width);
                NativeMediaOptions.Set(input, "height", height);
            }
            else warnings.Add(Unsupported("size"));
        }
        if (image is not null) NativeMediaOptions.Set(input, "image", image);
        var generated = await GenerateAsync(model, prompt, input, headers, ct);
        var items = Array(Property(generated.Output, "images")).Select(item => (Url: String(item, "url"), Mime: String(item, "content_type")))
            .Where(item => !string.IsNullOrWhiteSpace(item.Url)).ToArray();
        if (items.Length == 0 && String(generated.Data, "output_url") is { Length: > 0 } url) items = [(url, null)];
        if (items.Length == 0) throw new JsonException("PreAPI returned no image artifacts.");

        List<OpenAIImageData> images = [];
        string? format = null;
        using var assets = clients.CreateClient(Assets);
        foreach (var item in items)
        {
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, item.Url!, Fallback(item.Mime, "image/png"), ImageLimit, ct);
            format ??= mime switch { "image/jpeg" => "jpeg", "image/svg+xml" => "svg", _ => mime["image/".Length..] };
            images.Add(new() { B64Json = data });
        }
        var extra = new Dictionary<string, JsonElement>
        {
            ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(generated, items.Select(item => item.Url).ToArray()), Json)
        };
        if (warnings.Count > 0) extra["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
        return new() { Created = generated.Time.ToUnixTimeSeconds(), Data = images, OutputFormat = format, AdditionalProperties = extra };
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var input = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields);
        if (!string.IsNullOrWhiteSpace(request.Voice)) NativeMediaOptions.Set(input, "voice", request.Voice);
        if (!string.IsNullOrWhiteSpace(request.ResponseFormat)) NativeMediaOptions.Set(input, "output_format", request.ResponseFormat);
        if (!string.IsNullOrWhiteSpace(request.Instructions)) NativeMediaOptions.Set(input, "instructions", request.Instructions);
        if (request.Speed is { } speed) NativeMediaOptions.Set(input, "speed", speed);
        var generated = await GenerateAsync(request.Model, request.Input, input, headers, ct);
        var (url, hint) = Artifact(generated, "audio");
        using var assets = clients.CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, Fallback(hint,
            request.ResponseFormat switch { "wav" => "audio/wav", "flac" => "audio/flac", "opus" => "audio/ogg", "aac" => "audio/aac", _ => "audio/mpeg" }), ImageLimit, ct);
        var audio = new ByteArrayContent(Convert.FromBase64String(data));
        audio.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(audio, Metadata(generated, url));
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var input = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        if (!string.IsNullOrWhiteSpace(request.Resolution)) NativeMediaOptions.Set(input, "resolution", request.Resolution);
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) NativeMediaOptions.Set(input, "aspect_ratio", request.AspectRatio);
        if (request.Seed is { } seed) NativeMediaOptions.Set(input, "seed", seed);
        if (request.Duration is { } duration) NativeMediaOptions.Set(input, "duration", duration);
        if (request.Image is { Data: { Length: > 0 } data } image)
            NativeMediaOptions.Set(input, "image", data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? data : $"data:{image.MediaType};base64,{data}");
        List<object> warnings = [];
        if (request.N is > 1) warnings.Add(Unsupported("n"));
        if (request.Fps is not null) warnings.Add(Unsupported("fps"));
        if (request.InputReferences?.Any() == true || request.FrameImages?.Any() == true) warnings.Add(Unsupported("image_references"));
        var generated = await GenerateAsync(request.Model, request.Prompt, input, headers, ct);
        var (url, mime) = Artifact(generated, "video");
        PublicMediaDelivery.RequirePublicHttpsUri(url);
        var job = new VideoJob(url, request.Model, mime);
        return new() { Operation = OperationPrefix + Protector(generated.Key).Protect(JsonSerializer.Serialize(job, Json)), Warnings = warnings,
            ProviderMetadata = Metadata(generated, url), Response = new() { ModelId = request.Model, Timestamp = generated.Time.UtcDateTime, Headers = generated.Headers } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        VideoJob? job = null;
        if (operation.Length <= 32768 && operation.StartsWith(OperationPrefix, StringComparison.Ordinal))
        {
            try { job = JsonSerializer.Deserialize<VideoJob>(Protector(key).Unprotect(operation[OperationPrefix.Length..]), Json); }
            catch (Exception e) when (e is CryptographicException or FormatException or JsonException) { }
        }
        if (job is null) throw new ProviderRequestException("Invalid PreAPI video operation.");
        using var assets = clients.CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, job.Url, Fallback(job.Mime, "video/mp4"), 64 * 1024 * 1024, ct);
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }], Warnings = [],
            ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(new { url = job.Url }), key, job.Url)),
            Response = new() { ModelId = job.Model, Timestamp = DateTime.UtcNow } };
    }

    private async Task<Generation> GenerateAsync(string model, string? prompt, Dictionary<string, JsonElement> input,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("PreAPI requires a model and prompt.");
        NativeMediaOptions.Set(input, "prompt", prompt);
        var key = RequiredKey(credentials, Id);
        var time = DateTimeOffset.UtcNow;
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "generate", JsonContent.Create(new { model, input }, options: Json), "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (Property(raw, "success").ValueKind == JsonValueKind.False) throw new IOException("PreAPI generation failed.");
        var data = Property(raw, "data");
        if (data.ValueKind != JsonValueKind.Object) throw new JsonException("PreAPI returned no generation data.");
        return new(raw, data, Property(data, "output"), key, time, NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private IDataProtector Protector(string key) => protection.CreateProtector("Streaik.PreAPI.Video.v2", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
    private static object Unsupported(string feature) => new { type = "unsupported", feature };
    private static string Fallback(string? hint, string fallback) => MediaTypeHeaderValue.TryParse(hint, out var type) && type.MediaType is { } mime
        && mime.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase) ? mime.ToLowerInvariant() : fallback;
    private static (string Url, string? Mime) Artifact(Generation generated, string kind)
    {
        var artifact = Property(generated.Output, kind);
        return (String(artifact, "url") ?? String(generated.Data, "output_url") ?? throw new JsonException($"PreAPI returned no {kind} URL."), String(artifact, "content_type"));
    }

    private static Dictionary<string, JsonElement> Metadata(Generation generated, params string?[] urls)
    {
        var raw = NativeMediaOptions.SafeResult(generated.Raw, generated.Key);
        foreach (var url in urls.Append(String(generated.Data, "output_url")).OfType<string>().Distinct(StringComparer.Ordinal))
            raw = NativeMediaOptions.SafeResult(raw, generated.Key, url);
        return NativeMediaOptions.Metadata(Id, raw);
    }

    private sealed record VideoJob(string Url, string Model, string? Mime);
    private sealed record Generation(JsonElement Raw, JsonElement Data, JsonElement Output, string Key,
        DateTimeOffset Time, Dictionary<string, string> Headers);
}
