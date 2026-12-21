using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class PoeProvider
{
    private static readonly HashSet<string> VideoControls = new(NativeVideoMedia.Controls, StringComparer.OrdinalIgnoreCase)
        { "prompt", "operation", "id", "status", "image" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("Poe requires a video prompt.");
        var fields = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(fields, "model", request.Model);
        Set(fields, "prompt", request.Prompt);
        if (request.Duration is { } seconds) NativeVideoMedia.Default(fields, "seconds", seconds);
        if (!string.IsNullOrWhiteSpace(request.Resolution)) NativeVideoMedia.Default(fields, "size", request.Resolution);
        if (request.Image is { } image) Set(fields, "input_image", InputImage(image));

        var warnings = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) Warn("aspect_ratio");
        if (request.Seed is not null) Warn("seed");
        if (request.Fps is not null) Warn("fps");
        if (request.N is > 1) Warn("n");
        if (request.InputReferences?.Any() == true) Warn("input_references");
        if (request.FrameImages?.Any() == true) Warn("frame_images");
        if (request.GenerateAudio is not null) Warn("generate_audio");
        void Warn(string feature) => warnings.Add(new { type = "unsupported", feature });

        var key = ApiKey();
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "videos", fields, Bearer(key), headers, Json, ct);
        var id = String(body, "id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("Poe returned an invalid video ID.");
        return new()
        {
            Operation = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id!, request.Model), Json)),
            Warnings = warnings, ProviderMetadata = VideoMetadata(body, key),
            Response = new() { ModelId = request.Model, Timestamp = ReadTimestamp(body, "created_at") ?? DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(pair => pair.Value is not null)
                    .ToDictionary(pair => pair.Key, pair => pair.Value!) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ReadJob(operation);
        var key = ApiKey();
        using var client = CreateClient();
        var path = $"videos/{job.Id}";
        using var poll = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(poll, Json, ct);
        if (String(body, "id") is { } id && id != job.Id) throw new JsonException("Poe returned a different video ID.");
        var status = String(body, "status")?.ToLowerInvariant();
        var metadata = VideoMetadata(body, key);
        var response = new HeaderResponseData { ModelId = job.Model, Headers = NativeHttp.SafeResponseMetadataHeaders(poll),
            Timestamp = ReadTimestamp(body, "completed_at") ?? ReadTimestamp(body, "created_at") ?? DateTime.UtcNow };
        if (status is "failed" or "error" or "cancelled" or "canceled")
            return new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(body, key, "Poe video generation failed."), ProviderMetadata = metadata, Response = response };
        if (status != "completed") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };

        using var content = await SendAsync(client, HttpMethod.Get, path + "/content", null, "Bearer", key, headers, ct);
        var mime = content.Content.Headers.ContentType?.MediaType;
        if (mime is not (null or "application/octet-stream") && !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            throw new JsonException("Poe returned an unexpected video content type.");
        await using var stream = await content.Content.ReadAsStreamAsync(ct);
        var result = NativeVideoMedia.Completed(await BoundedBase64Async(stream, NativeVideoMedia.InlineLimit, ct),
            mime is null or "application/octet-stream" ? "video/mp4" : mime);
        result.ProviderMetadata = metadata;
        result.Response = response;
        return result;
    }

    private static string InputImage(VideoFile image)
    {
        var data = image.Type == "file" && image.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
            ? image.Data?.Trim() : null;
        if (data?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true)
        {
            var comma = data.IndexOf(',');
            data = comma > 0 && data.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                && data.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase) ? data[(comma + 1)..] : null;
        }
        if (string.IsNullOrWhiteSpace(data)) throw new ProviderRequestException("Poe requires a base64 input image.", 422);
        try { _ = Convert.FromBase64String(data); }
        catch (FormatException) { throw new ProviderRequestException("Poe requires a valid base64 input image.", 422); }
        return data;
    }

    private static DateTime? ReadTimestamp(JsonElement body, string field)
        => Property(body, field) switch
        {
            { ValueKind: JsonValueKind.String } text when text.TryGetDateTimeOffset(out var value) => value.UtcDateTime,
            { ValueKind: JsonValueKind.Number } number when number.TryGetInt64(out var value) && value is >= -62135596800 and <= 253402300799
                => DateTimeOffset.FromUnixTimeSeconds(value).UtcDateTime,
            _ => null
        };

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement body, string key)
        => Metadata(Id, SafeMediaResult(body, key, new[] { String(body, "url"), String(body, "video_url") }.OfType<string>()));

    private static VideoJob ReadJob(string operation)
    {
        try
        {
            if (operation.Length <= 4096 && JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(operation), Json) is { } job
                && NativeVideoMedia.ValidId(job.Id) && job.Model is { Length: > 0 and <= 512 }
                && !string.IsNullOrWhiteSpace(job.Model) && !job.Model.Any(char.IsControl)) return job;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or JsonException) { }
        throw new ProviderRequestException("Invalid Poe video operation.");
    }

    private sealed record VideoJob(string Id, string Model);
}
