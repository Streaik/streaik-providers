using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.DataProtection;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Lyceum;

internal sealed partial class LyceumProvider
{
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "video_url", "reference_image_url", "stream" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.InputReferences?.ToArray() is not [var video] || request.Image is not { } image || string.IsNullOrWhiteSpace(request.Model))
            throw new ProviderRequestException("Lyceum requires a model, one inline video reference, and one inline image.", 422);
        var videoFile = DecodeMedia(video, "video/", VideoLimit);
        var imageFile = DecodeMedia(image, "image/", ImageLimit);
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        var key = ApiKey();
        using var client = CreateClient();
        var uploads = new List<string>(2);
        try
        {
            var videoKey = await UploadAsync(client, videoFile, "video", uploads, key, headers, ct);
            var imageKey = await UploadAsync(client, imageFile, "image", uploads, key, headers, ct);
            using var response = await SendAsync(client, HttpMethod.Post, "storage/credentials", null, "Bearer", key, headers, ct);
            var storage = await NativeHttp.ReadAsync<StorageCredentials>(response, Json, ct);
            var (videoUrl, imageUrl) = await PresignAsync(storage, videoKey, imageKey, ct);
            NativeMediaOptions.Set(fields, "model", request.Model);
            NativeMediaOptions.Set(fields, "video_url", videoUrl);
            NativeMediaOptions.Set(fields, "reference_image_url", imageUrl);
            if (!string.IsNullOrWhiteSpace(request.Resolution) || !fields.ContainsKey("resolution"))
                NativeMediaOptions.Set(fields, "resolution", string.IsNullOrWhiteSpace(request.Resolution) ? "720p" : request.Resolution);
            // This error body can echo presigned references. Use the status without surfacing it.
            using var submit = new HttpRequestMessage(HttpMethod.Post, "videos/generations") { Content = JsonContent.Create(fields, options: Json) };
            Bearer(key)(submit.Headers);
            NativeHttp.ApplyHeaders(submit, headers);
            using var generated = await client.SendAsync(submit, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!generated.IsSuccessStatusCode) throw new HttpRequestException("Lyceum video generation failed.", null, generated.StatusCode);
            var raw = await NativeHttp.ReadAsync<JsonElement>(generated, Json, ct);
            var output = PublicMediaDelivery.RequirePublicHttpsUri(String(raw, "video_url"));
            var safe = NativeMediaOptions.SafeMediaResult(raw, key, [output.OriginalString, videoUrl, imageUrl]);
            var job = new VideoJob(request.Model, output.AbsoluteUri, videoKey, imageKey);
            var warnings = new List<object>();
            if (!string.IsNullOrWhiteSpace(request.Prompt)) warnings.Add(Unsupported("prompt"));
            if (!string.IsNullOrWhiteSpace(request.AspectRatio)) warnings.Add(Unsupported("aspectRatio"));
            if (request.Seed is not null) warnings.Add(Unsupported("seed"));
            if (request.Duration is not null) warnings.Add(Unsupported("duration"));
            if (request.Fps is not null) warnings.Add(Unsupported("fps"));
            if (request.N is not null) warnings.Add(Unsupported("n"));
            if (request.FrameImages?.Any() == true) warnings.Add(Unsupported("frameImages"));
            if (request.GenerateAudio is not null) warnings.Add(Unsupported("generateAudio"));
            return new() { Operation = VideoProtector(key).Protect(JsonSerializer.Serialize(job, Json)), Warnings = warnings,
                ProviderMetadata = NativeMediaOptions.Metadata(Id, safe), Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                    Headers = NativeHttp.SafeResponseMetadataHeaders(generated) } };
        }
        catch
        {
            await CleanupAsync(client, uploads, key);
            throw;
        }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        VideoJob? job = null;
        if (operation.Length is > 0 and <= 32768)
        {
            try { job = JsonSerializer.Deserialize<VideoJob>(VideoProtector(key).Unprotect(operation), Json); }
            catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException) { }
        }
        if (job is null) throw new ProviderRequestException("Invalid Lyceum video operation.");
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        var info = new HeaderResponseData { ModelId = job.Model, Timestamp = DateTime.UtcNow };
        string[] uploads = [job.VideoKey, job.ImageKey];
        try
        {
            var fallback = new Uri(job.Output).AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4";
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, job.Output, fallback, VideoLimit, ct);
            if (data.Length == 0 || !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid video output.");
            return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
                Warnings = await CleanupAsync(client, uploads, key), ProviderMetadata = NativeMediaOptions.Metadata(Id, new { status = "completed" }), Response = info };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or ProviderRequestException)
        {
            await CleanupAsync(client, uploads, key);
            return new VideoOperationErrorResult { Error = "Lyceum video delivery failed.",
                ProviderMetadata = NativeMediaOptions.Metadata(Id, new { status = "download_failed" }), Response = info };
        }
    }

    private static async Task<string> UploadAsync(HttpClient client, (byte[] Bytes, string Mime) file, string kind, List<string> uploads,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var suffix = file.Mime switch { "video/mp4" => "mp4", "video/webm" => "webm", "video/quicktime" => "mov",
            "image/png" => "png", "image/jpeg" => "jpg", "image/webp" => "webp", "image/gif" => "gif", _ => "bin" };
        var requested = $"streaik/{kind}/{Guid.NewGuid():N}.{suffix}";
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(file.Bytes) { Headers = { ContentType = new(file.Mime) } }, "file", Path.GetFileName(requested));
        // A missing reply does not guarantee that the upload failed.
        uploads.Add(requested);
        using var response = await SendAsync(client, HttpMethod.Post, $"storage/upload?key={Uri.EscapeDataString(requested)}", form, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var actual = String(raw, "key");
        if (actual is not { Length: > 0 and <= 1024 } || !actual.Split('/').All(part => part.Length > 0 && part is not ("." or "..")
            && part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')))
            throw new JsonException("Lyceum returned no valid storage key.");
        uploads[^1] = actual;
        return actual;
    }

    private static async Task<List<object>> CleanupAsync(HttpClient client, IEnumerable<string> uploads, string key)
    {
        var warnings = new List<object>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var upload in uploads)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, "storage/delete/" + string.Join('/', upload.Split('/').Select(Uri.EscapeDataString)));
                Bearer(key)(request.Headers);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound) continue;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { }
            warnings.Add(new { type = "cleanup_failed", feature = "temporary_upload" });
        }
        return warnings;
    }

    private static async Task<(string Video, string Image)> PresignAsync(StorageCredentials storage, string video, string image, CancellationToken ct)
    {
        var endpoint = PublicMediaDelivery.RequirePublicHttpsUri(storage.Endpoint);
        var now = DateTimeOffset.UtcNow;
        var expiry = now.AddMinutes(10);
        if (storage.ExpiresAt != default && storage.ExpiresAt < expiry) expiry = storage.ExpiresAt;
        if (expiry <= now || endpoint.Query.Length != 0 || string.IsNullOrWhiteSpace(storage.AccessKey)
            || string.IsNullOrWhiteSpace(storage.SecretKey) || string.IsNullOrWhiteSpace(storage.BucketName))
            throw new JsonException("Lyceum returned invalid storage credentials.");
        AWSCredentials credentials = string.IsNullOrEmpty(storage.SessionToken)
            ? new BasicAWSCredentials(storage.AccessKey, storage.SecretKey)
            : new SessionAWSCredentials(storage.AccessKey, storage.SecretKey, storage.SessionToken);
        using var s3 = new AmazonS3Client(credentials, new AmazonS3Config { ServiceURL = endpoint.AbsoluteUri,
            AuthenticationRegion = string.IsNullOrWhiteSpace(storage.Region) ? "us-east-1" : storage.Region, ForcePathStyle = true });
        return (await Sign(video), await Sign(image));

        Task<string> Sign(string key)
        {
            ct.ThrowIfCancellationRequested();
            return s3.GetPreSignedURLAsync(new GetPreSignedUrlRequest { BucketName = storage.BucketName, Key = key,
                Verb = HttpVerb.GET, Expires = expiry.UtcDateTime });
        }
    }

    private IDataProtector VideoProtector(string key) => protection.CreateProtector("Streaik.Lyceum.Video.v1",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));

    private static (byte[] Bytes, string Mime) DecodeMedia(VideoFile file, string prefix, int limit)
    {
        if (file is VideoFileUrl || file.Type is not ("file" or "base64") || file.Data is not { Length: > 0 } data
            || !MediaTypeHeaderValue.TryParse(file.MediaType, out var type) || type.MediaType is not { } mime
            || !mime.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException($"Lyceum requires inline {prefix.TrimEnd('/')} data.", 422);
        var encoded = data.AsSpan();
        if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = encoded.IndexOf(',');
            if (comma is < 12 or > 96 || !encoded[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                || !encoded[5..(comma - 7)].Equals(mime, StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Invalid Lyceum media data URL.");
            encoded = encoded[(comma + 1)..];
        }
        if (encoded.Length > 4L * ((limit + 2L) / 3)) throw new ProviderRequestException("Lyceum upload exceeds the size limit.", 413);
        if (!Base64.IsValid(encoded, out var length) || length == 0) throw new ProviderRequestException("Invalid Lyceum base64 media.");
        if (length > limit) throw new ProviderRequestException("Lyceum upload exceeds the size limit.", 413);
        var bytes = new byte[length];
        if (!Convert.TryFromBase64Chars(encoded, bytes, out _)) throw new ProviderRequestException("Invalid Lyceum base64 media.");
        return (bytes, mime.ToLowerInvariant());
    }

    private sealed record VideoJob(string Model, string Output, string VideoKey, string ImageKey);
    private sealed record StorageCredentials(string AccessKey, string SecretKey, string? SessionToken, string Endpoint,
        string BucketName, string? Region, DateTimeOffset ExpiresAt);
}
