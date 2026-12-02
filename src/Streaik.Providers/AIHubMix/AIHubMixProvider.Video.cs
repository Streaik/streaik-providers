using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AIHubMix;

internal sealed partial class AIHubMixProvider : IVideoProvider
{
    private const string VideoPath = "videos";
    private const string OperationPrefix = "ahmv1_";
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "duration", "resolution" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("AIHubMix video requires a prompt.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        if (request.Duration is { } seconds) NativeMediaOptions.Set(payload, "seconds", seconds.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(request.Resolution)) NativeMediaOptions.Set(payload, "size", request.Resolution);
        if ((request.Image ?? request.InputReferences?.FirstOrDefault()) is { } reference)
            NativeMediaOptions.Set(payload, "input_reference", new { image_url = ImageReference(reference) });

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, VideoPath, payload, Bearer(ApiKey()), headers, Json, ct);
        var id = String(body, "id");
        if (!ValidJobId(id)) throw new JsonException("AIHubMix returned no valid video ID.");
        return new()
        {
            Operation = OperationPrefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id!, request.Model), Json)),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body), Warnings = VideoWarnings(request),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(pair => pair.Key, pair => pair.Value!) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = DecodeOperation(operation);
        using var client = CreateClient();
        var key = ApiKey();
        var path = $"{VideoPath}/{Uri.EscapeDataString(job.Id)}";
        using var status = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(status, Json, ct);
        var state = String(body, "status")?.ToLowerInvariant();
        var metadata = NativeMediaOptions.Metadata(Id, body);
        var response = new HeaderResponseData { ModelId = job.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(status) };
        if (state is "failed" or "canceled" or "cancelled")
            return new VideoOperationErrorResult { Error = String(Property(body, "error"), "message") ?? String(body, "error")
                ?? $"AIHubMix video job {state}.", ProviderMetadata = metadata, Response = response };
        if (state is not "completed") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };

        using var output = await SendAsync(client, HttpMethod.Get, path + "/content", null, "Bearer", key, headers, ct);
        var mime = output.Content.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream") mime = "video/mp4";
        if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new IOException("AIHubMix returned non-video content.");
        if (output.Content.Headers.ContentLength > VideoLimit) throw new ProviderRequestException("Video exceeds the gateway's inline size limit.", 413);
        await using var stream = await output.Content.ReadAsStreamAsync(ct);
        var video = await BoundedBase64Async(stream, VideoLimit, ct);
        var warnings = new List<object>();
        try
        {
            using var cleanup = await SendAsync(client, HttpMethod.Delete, path, null, "Bearer", key, headers, ct);
        }
        catch (HttpRequestException ex) { warnings.Add(new { type = "cleanup", feature = "video deletion", statusCode = (int?)ex.StatusCode }); }
        catch (IOException) { warnings.Add(new { type = "cleanup", feature = "video deletion" }); }
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = video, MediaType = mime }],
            ProviderMetadata = metadata, Response = response, Warnings = warnings };
    }

    private static VideoJob DecodeOperation(string operation)
    {
        if (operation.Length <= 4096 && operation.StartsWith(OperationPrefix, StringComparison.Ordinal))
        {
            try
            {
                var job = JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(operation[OperationPrefix.Length..]), Json);
                if (job is not null && ValidJobId(job.Id) && !string.IsNullOrWhiteSpace(job.Model)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        }
        throw new ProviderRequestException("Invalid AIHubMix video operation.");
    }

    private static bool ValidJobId(string? id) => id is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(id)
        && id is not ("." or "..") && !id.Any(ch => char.IsControl(ch) || ch is '/' or '\\');

    private static string ImageReference(VideoFile file) => file switch
    {
        VideoFileUrl url => PublicMediaDelivery.RequirePublicHttpsUri(url.Url).AbsoluteUri,
        { Data: { } data } when data.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) => data,
        { Data: { Length: > 0 } data, MediaType: { } mime } when mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) => $"data:{mime};base64,{data}",
        _ => throw new ProviderRequestException("AIHubMix video input_reference must be an image.")
    };

    private static IEnumerable<object> VideoWarnings(VideoRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) yield return new { type = "unsupported", feature = "aspectRatio" };
        if (request.Seed is not null) yield return new { type = "unsupported", feature = "seed" };
        if (request.Fps is not null) yield return new { type = "unsupported", feature = "fps" };
        if (request.N is > 1) yield return new { type = "unsupported", feature = "n" };
        if (request.GenerateAudio is not null) yield return new { type = "unsupported", feature = "generateAudio" };
        if (request.FrameImages?.Any() == true) yield return new { type = "unsupported", feature = "frameImages" };
        if (request.InputReferences?.Skip(request.Image is null ? 1 : 0).Any() == true)
            yield return new { type = "unsupported", feature = "multiple inputReferences" };
    }

    private sealed record VideoJob(string Id, string Model);
}
