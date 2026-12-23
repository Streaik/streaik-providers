using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CheaperInferenceProvider
{
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "image", "inputReferences", "frame_images", "frameImages", "generate_audio" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        Set("n", request.N); Set("resolution", request.Resolution);
        Set("aspect_ratio", request.AspectRatio); Set("seed", request.Seed); Set("fps", request.Fps); Set("audio", request.GenerateAudio);
        if (request.Duration is { } duration)
        {
            payload.Remove("duration");
            Set("duration_seconds", duration);
        }
        if (request.Image is { } image) Set("image_url", Reference(image));
        if (request.InputReferences?.Select(Reference).ToArray() is { Length: > 0 } references) Set("input_references", references);

        var warnings = new List<object>();
        if (request.FrameImages?.Any() == true)
            warnings.Add(new { type = "unsupported", feature = "frameImages", details = "Cheaper Inference accepts image and input references, not named frames." });

        using var client = CreateClient();
        client.Timeout = TimeSpan.FromSeconds(810);
        var key = ApiKey();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "videos/generations", payload, Bearer(key), headers, Json, ct);
        var outputs = new List<CheaperInferenceVideos.Asset>();
        var remaining = VideoLimit;
        foreach (var output in Array(Property(body, "videos")))
        {
            var value = output.ValueKind == JsonValueKind.String ? output.GetString()
                : First(output, "b64_video", "b64_json", "base64", "base64_data", "data", "url", "video_url");
            if (string.IsNullOrWhiteSpace(value)) continue;
            var mime = First(output, "media_type", "mime_type");
            if (mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true)
                mime = Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
                    ? "video/webm" : "video/mp4";
            var isUrl = Uri.TryCreate(value, UriKind.Absolute, out var asset) && asset.Scheme is "http" or "https";
            if (isUrl) PublicMediaDelivery.RequirePublicHttpsUri(value);
            else if ((remaining -= (int)((long)value.Length * 3 / 4)) < 0)
                throw new ProviderRequestException("Media exceeds the gateway's inline size limit.", 413);
            outputs.Add(new(value, mime));
        }
        if (outputs.Count == 0) throw new IOException("Cheaper Inference returned no videos.");

        var metadata = RawMetadata(body, key, "videos", "b64_video", "b64_json", "base64", "base64_data", "data", "url", "video_url");
        var response = new HeaderResponseData { ModelId = request.Model, Timestamp = Timestamp(body).UtcDateTime,
            Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(header => header.Value is not null)
                .ToDictionary(header => header.Key, header => header.Value!, StringComparer.OrdinalIgnoreCase) };
        var job = new CheaperInferenceVideos.Result(outputs, metadata, response);
        var operation = videos.Store(key, job);
        return new() { Operation = operation, ProviderMetadata = metadata, Response = job.CreateResponse(), Warnings = warnings };

        void Set<T>(string field, T value) { if (value is not null) NativeMediaOptions.Set(payload, field, value); }
        static string Reference(VideoFile file) => file is VideoFileUrl url ? url.Url : $"data:{file.MediaType};base64,{file.Data}";
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = videos.Get(ApiKey(), operation);
        var response = job.CreateResponse();
        using var assets = CreateClient(Assets);
        var output = new List<VideoOperationVideoData>();
        var remaining = VideoLimit;
        try
        {
            foreach (var asset in job.Outputs)
            {
                ct.ThrowIfCancellationRequested();
                var (data, mime, bytes) = await ReadAssetAsync(assets, asset.Value, asset.Mime, remaining, ct);
                remaining -= bytes;
                output.Add(new() { Type = "base64", Data = data, MediaType = mime });
            }
            return new VideoOperationCompletedResult { Videos = output, ProviderMetadata = job.Metadata, Response = response };
        }
        catch (Exception error) when (error is IOException or HttpRequestException or ProviderRequestException)
        {
            return new VideoOperationErrorResult { Error = "Cheaper Inference video output could not be loaded.",
                ProviderMetadata = job.Metadata, Response = response };
        }
    }
}

// The upstream delivers completed assets on submit and has no status endpoint for this call.
// Keep them briefly on the gateway rather than embedding media or signed URLs in poll handles.
internal sealed class CheaperInferenceVideos : IDisposable
{
    private const string Prefix = "civ1_";
    private readonly MemoryCache _entries = new(new MemoryCacheOptions { SizeLimit = 256L * 1024 * 1024 });

    internal sealed record Asset(string Value, string Mime);
    internal sealed record Result(IReadOnlyList<Asset> Outputs, Dictionary<string, JsonElement> Metadata, HeaderResponseData Response)
    {
        // The gateway rewrites the public model ID on each response.
        internal HeaderResponseData CreateResponse() => new() { ModelId = Response.ModelId, Timestamp = Response.Timestamp, Headers = Response.Headers };
    }

    internal string Store(string key, Result result)
    {
        var operation = Prefix + Guid.NewGuid().ToString("N");
        var cacheKey = CacheKey(key, operation);
        var size = 1024 + 2L * (result.Outputs.Sum(asset => (long)asset.Value.Length)
            + result.Metadata.Values.Sum(value => (long)value.GetRawText().Length));
        _entries.Set(cacheKey, result, new MemoryCacheEntryOptions { Size = size, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15) });
        if (!_entries.TryGetValue(cacheKey, out _)) throw new ProviderRequestException("Cheaper Inference video storage is temporarily full.", 503);
        return operation;
    }

    internal Result Get(string key, string operation)
        => operation.Length == Prefix.Length + 32 && operation.StartsWith(Prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(operation.AsSpan(Prefix.Length), "N", out _)
            && _entries.TryGetValue<Result>(CacheKey(key, operation), out var value) && value is not null
                ? value : throw new ProviderRequestException("Cheaper Inference video operation was not found or has expired.", 404);

    private static string CacheKey(string key, string operation) => operation + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public void Dispose() => _entries.Dispose();
}
