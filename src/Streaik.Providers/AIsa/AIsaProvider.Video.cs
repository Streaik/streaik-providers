using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AIsaProvider
{
    private const string VideoPath = "video/generations";
    private const string VideoPrefix = "aisav1_";
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt" };
    private static readonly HashSet<string> VideoUrlFields = new(StringComparer.OrdinalIgnoreCase) { "url", "video_url", "result_url", "file_url" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        payload["model"] = JsonSerializer.SerializeToElement(request.Model);
        payload["prompt"] = JsonSerializer.SerializeToElement(request.Prompt);
        Set("duration", request.Duration);
        Set("resolution", request.Resolution);
        Set("aspect_ratio", request.AspectRatio);
        Set("seed", request.Seed);
        Set("fps", request.Fps);
        Set("n", request.N);
        Set("generate_audio", request.GenerateAudio);
        if (request.Image is { } image) Set("image", Reference(image));
        if (request.InputReferences?.Any() == true) Set("input_references", request.InputReferences.Select(Reference));
        if (request.FrameImages?.Any() == true)
            Set("frame_images", request.FrameImages.Select(frame => new { frame_type = frame.FrameType, image = Reference(frame.Image) }));

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, VideoPath, payload, Bearer(ApiKey()), headers, Json, ct);
        var data = VideoData(body);
        var id = VideoValue(body, "task_id") ?? VideoValue(body, "id") ?? VideoValue(data, "task_id") ?? VideoValue(data, "id");
        if (!ValidTaskId(id)) throw new JsonException("AIsa did not return a valid task_id.");
        var operation = VideoPrefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id!, request.Model), Json))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return new()
        {
            Operation = operation, Warnings = [], ProviderMetadata = VideoMetadata(body),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = SafeHeaders(upstream) }
        };

        void Set<T>(string key, T value)
        {
            if (value is not null) payload[key] = JsonSerializer.SerializeToElement(value, Json);
        }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = DecodeVideoJob(operation);
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Get, $"{VideoPath}/{Uri.EscapeDataString(job.TaskId)}", null, "Bearer", ApiKey(), headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var data = VideoData(body);
        var status = (VideoValue(data, "status") ?? VideoValue(body, "status") ?? "unknown").Trim().ToUpperInvariant();
        var metadata = VideoMetadata(body);
        var response = new HeaderResponseData { ModelId = job.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        if (status is "FAILURE" or "FAILED" or "ERROR" or "CANCELED" or "CANCELLED")
            return Failure(VideoValue(data, "fail_reason") ?? VideoValue(data, "error") ?? VideoValue(body, "message") ?? $"AIsa video job {status}.");
        if (status is not ("SUCCESS" or "SUCCEEDED" or "COMPLETED" or "DONE"))
            return new VideoOperationPendingResult { Warnings = [], ProviderMetadata = metadata, Response = response };

        var urls = VideoUrls(body).Distinct(StringComparer.Ordinal).ToArray();
        if (urls.Length == 0) return Failure("AIsa completed without a video URL.");
        using var assets = CreateClient(AssetClient);
        var videos = new List<VideoOperationVideoData>();
        foreach (var url in urls)
        {
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var fallback = uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4";
            var (bytes, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, fallback, VideoLimit, ct);
            videos.Add(new() { Type = "base64", Data = bytes, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = videos, Warnings = [], ProviderMetadata = metadata, Response = response };

        VideoOperationErrorResult Failure(string error) => new() { Error = error, ProviderMetadata = metadata, Response = response };
    }

    private static string Reference(VideoFile file)
    {
        var data = file.GetDataOrUrl();
        if (file is VideoFileUrl || data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || (Uri.TryCreate(data, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")) return data;
        var mime = string.IsNullOrWhiteSpace(file.MediaType) ? "image/png" : file.MediaType;
        return $"data:{mime};base64,{data}";
    }

    private static JsonElement VideoData(JsonElement body)
        => Property(body, "data") is { ValueKind: JsonValueKind.Object } data ? data : body;

    private static string? VideoValue(JsonElement body, string name) => Property(body, name) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } value => value.GetRawText(),
        { ValueKind: JsonValueKind.Object } value => String(value, "message"),
        _ => null
    };

    private static IEnumerable<string> VideoUrls(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                foreach (var url in VideoUrls(item)) yield return url;
        if (value.ValueKind != JsonValueKind.Object) yield break;
        foreach (var field in value.EnumerateObject())
        {
            if (VideoUrlFields.Contains(field.Name) && field.Value.ValueKind == JsonValueKind.String
                && Uri.TryCreate(field.Value.GetString(), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                yield return field.Value.GetString()!;
            else
                foreach (var url in VideoUrls(field.Value)) yield return url;
        }
    }

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement body)
    {
        var raw = Copy(body);
        RemoveDeliveryUrls(raw);
        return NativeMediaOptions.Metadata(Id, raw);

        static void RemoveDeliveryUrls(JsonNode? node)
        {
            if (node is JsonArray array)
                foreach (var item in array) RemoveDeliveryUrls(item);
            if (node is not JsonObject obj) return;
            foreach (var (name, value) in obj.ToArray())
                if (VideoUrlFields.Contains(name) && value is JsonValue scalar && scalar.TryGetValue<string>(out var url)
                    && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") obj.Remove(name);
                else RemoveDeliveryUrls(value);
        }
    }

    private static bool ValidTaskId(string? id)
        => !string.IsNullOrWhiteSpace(id) && id.Length <= 1024 && id is not ("." or "..") && !id.Any(char.IsControl);

    private static VideoJob DecodeVideoJob(string operation)
    {
        if (!operation.StartsWith(VideoPrefix, StringComparison.Ordinal) || operation.Length > 8192)
            throw new ProviderRequestException("Invalid AIsa video operation.");
        var encoded = operation[VideoPrefix.Length..].Replace('-', '+').Replace('_', '/');
        try
        {
            var job = JsonSerializer.Deserialize<VideoJob>(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')), Json);
            if (job is not null && ValidTaskId(job.TaskId) && !string.IsNullOrWhiteSpace(job.Model)) return job;
        }
        catch (Exception e) when (e is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid AIsa video operation.");
    }

    private sealed record VideoJob(string TaskId, string Model);
}
