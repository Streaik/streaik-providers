using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

// Submissions are never retried. Polls and public asset requests must not inherit submission headers.
internal static class MediaJob
{
    internal static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();
    internal static HttpRequestMessage Submit(string path, Dictionary<string, JsonElement> body, string key,
        IReadOnlyDictionary<string, string> headers, string header = "Idempotency-Key")
    {
        var id = body.Remove("idempotency_key", out var option) ? option.GetString() : headers.GetValueOrDefault(header);
        if (id != null && (string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl) || header == "Idempotency-Key" &&
            (id.Length is < 8 or > 128 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or ':' or '-')))))
            throw new ProviderRequestException("Invalid media idempotency key.");
        var request = NativeHttp.Post(path, body, NativeHttp.Bearer(key), EmptyHeaders, Json, "application/json");
        request.Headers.Add(header, id ?? Guid.NewGuid().ToString("D"));
        return request;
    }

    internal static string JobId(JsonElement body) => String(body, "id") is { } id && NativeVideoMedia.ValidId(id)
        ? id : throw new JsonException("Missing or invalid media job ID.");

    internal static Dictionary<string, JsonElement> ImageOptions(string provider, OpenAIImageGenerationRequest? generate, OpenAIImageEditRequest? edit)
    {
        var body = Read(provider, generate?.AdditionalProperties ?? edit?.AdditionalProperties,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "stream", "response_format", "image", "images", "mask" }, true);
        if ((generate?.Prompt ?? edit?.Prompt) is { Length: > 0 } prompt) Set(body, "prompt", prompt);
        if ((generate?.Background ?? edit?.Background) is { } background) NativeVideoMedia.Default(body, "background", background);
        return body;
    }

    internal static Dictionary<string, JsonElement> VideoOptions(string provider, VideoRequest request, string audio)
    {
        if (request.N > 1) throw new ProviderRequestException("Submit one video per request.", 422);
        var body = ReadScoped(provider, request.ProviderOptions, NativeVideoMedia.Controls);
        if (request.Prompt is { Length: > 0 }) NativeVideoMedia.Default(body, "prompt", request.Prompt);
        if (request.Duration is { } duration) NativeVideoMedia.Default(body, "duration", duration);
        if (request.Resolution is { } resolution) NativeVideoMedia.Default(body, "resolution", resolution);
        if (request.Seed is { } seed) NativeVideoMedia.Default(body, "seed", seed);
        if (request.AspectRatio is { } ratio) NativeVideoMedia.Default(body, "aspect_ratio", ratio);
        if (request.GenerateAudio is { } sound) NativeVideoMedia.Default(body, audio, sound);
        return body;
    }

    internal static IEnumerable<(VideoFile File, string Family, string Role)> References(VideoRequest request)
    {
        if (request.Image != null) yield return (request.Image, "image", "first_frame");
        foreach (var frame in request.FrameImages ?? [])
            yield return (frame.Image, "image", frame.FrameType is "first_frame" or "last_frame" ? frame.FrameType
                : throw new ProviderRequestException("Invalid video frame type."));
        foreach (var file in request.InputReferences ?? [])
            yield return (file, NativeVideoMedia.Family(file) ?? throw new ProviderRequestException("Expected image, audio or video reference."), "reference");
    }

    internal static async Task<string> InlineAsync(IFormFile file, CancellationToken ct)
    {
        await using var stream = file.OpenReadStream();
        return $"data:{file.ContentType};base64,{await BoundedBase64Async(stream, NativeVideoMedia.InlineLimit, ct)}";
    }

    internal static async Task<OpenAIImagesResponse> ImagesAsync(HttpClient assets, string provider, IEnumerable<string> urls,
        JsonElement details, JsonElement usage, decimal? cost, CancellationToken ct)
    {
        var metadata = ReportedProviderCost.Attach(Metadata(provider, details), cost);
        var images = new OpenAIImagesResponse { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = [],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(metadata, Json) } };
        var remaining = NativeVideoMedia.InlineLimit;
        foreach (var url in urls)
        {
            var (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, url, "image/png", remaining, ct);
            if (bytes.Count == 0) throw new IOException("Empty image asset.");
            remaining -= bytes.Count;
            images.Data.Add(new() { B64Json = Convert.ToBase64String(bytes.AsSpan()) });
            images.OutputFormat ??= mime == "image/svg+xml" ? "svg" : mime[6..];
        }
        if (images.Data.Count == 0) throw new JsonException("Missing image output.");
        return ImageProviderUsage.Capture(images, details, new(), usage);
    }

    internal static int PollSeconds(HttpResponseMessage response, int minimum)
    {
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow ?? TimeSpan.Zero;
        return (int)Math.Clamp(Math.Ceiling(delay.TotalSeconds), minimum, int.MaxValue);
    }

    internal static async Task<(JsonElement Body, int Delay)> VideoStatusAsync(HttpClient client, string path, string key, int minimum, CancellationToken ct, bool retryServerErrors = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        NativeHttp.Bearer(key)(request.Headers);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var delay = PollSeconds(response, minimum);
        if ((int)response.StatusCode is 429 or 503 || retryServerErrors && (int)response.StatusCode >= 500)
            return (default, delay);
        await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
        var job = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return (job, delay);
    }
}
