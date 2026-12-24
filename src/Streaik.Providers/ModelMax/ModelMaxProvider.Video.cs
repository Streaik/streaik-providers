using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ModelMax;

internal sealed partial class ModelMaxProvider
{
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "operation", "request_id" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidSegment(request.Model) || string.IsNullOrWhiteSpace(request.Prompt))
            throw new ProviderRequestException("ModelMax video requires a model and a prompt.");

        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        Dictionary<string, JsonElement> parameters = new(StringComparer.Ordinal);
        if (payload.TryGetValue("parameters", out var supplied))
        {
            if (supplied.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("ModelMax video parameters must be an object.");
            foreach (var property in supplied.EnumerateObject()) parameters[property.Name] = property.Value;
        }
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) NativeMediaOptions.Set(parameters, "aspect_ratio", request.AspectRatio);
        if (!string.IsNullOrWhiteSpace(request.Resolution)) NativeMediaOptions.Set(parameters, "resolution", request.Resolution);
        if (request.Duration is { } duration) NativeMediaOptions.Set(parameters, "duration_seconds", duration);
        if (request.GenerateAudio is { } audio) NativeMediaOptions.Set(parameters, "generate_audio", audio);
        if (request.N is { } count) NativeMediaOptions.Set(parameters, "sample_count", count);
        var references = request.InputReferences?.ToArray() ?? [];
        if ((request.Image ?? references.FirstOrDefault()) is { } image) NativeMediaOptions.Set(parameters, "image", VideoImage(image));
        NativeMediaOptions.Set(payload, "parameters", parameters);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);

        var warnings = new List<object>();
        if (references.Length > (request.Image is null ? 1 : 0))
            warnings.Add(new { type = "unsupported", feature = "multiple_input_references", details = "ModelMax accepts one parameters.image value." });
        if (request.FrameImages?.Any() == true) warnings.Add(new { type = "unsupported", feature = "frameImages" });
        if (request.Seed is not null) warnings.Add(new { type = "unsupported", feature = "seed" });
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });

        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, $"queue/{Uri.EscapeDataString(request.Model)}",
            JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var id = String(raw, "request_id");
        if (!ValidSegment(id)) throw new JsonException("ModelMax did not return a valid video request ID.");
        return new()
        {
            Operation = JsonSerializer.Serialize(new VideoJob(id!, request.Model), Json), Warnings = warnings,
            ProviderMetadata = VideoMetadata(raw, key), Response = VideoResponse(response, request.Model)
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<VideoJob>(operation, Json);
        if (job is null || !ValidSegment(job.Id) || !ValidSegment(job.Model)) throw new ProviderRequestException("Invalid ModelMax video operation.");
        var path = $"queue/{Uri.EscapeDataString(job.Model)}/requests/{Uri.EscapeDataString(job.Id)}";
        var key = ApiKey();
        using var client = CreateClient();
        using var statusResponse = await SendAsync(client, HttpMethod.Get, path + "/status", null, "Bearer", key, headers, ct);
        var status = await NativeHttp.ReadAsync<JsonElement>(statusResponse, Json, ct);
        if (VideoState(status) != "COMPLETED") return WaitOrFail(status, statusResponse, job.Model, key);

        using var resultResponse = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(resultResponse, Json, ct);
        if (VideoState(raw) != "COMPLETED") return WaitOrFail(raw, resultResponse, job.Model, key);

        var info = VideoResponse(resultResponse, job.Model);
        var urls = VideoUrls(raw).ToArray();
        var metadata = VideoMetadata(raw, key);
        if (urls.Length == 0)
            return new VideoOperationErrorResult { Error = "ModelMax completed the video job without content URLs.", ProviderMetadata = metadata, Response = info };

        using var delivery = CreateClient(Assets);
        var videos = new List<VideoOperationVideoData>();
        var remaining = 64 * 1024 * 1024;
        foreach (var url in urls)
        {
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var fallback = uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4";
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, remaining, ct);
            if (data.Length == 0) throw new IOException("ModelMax returned an empty video.");
            remaining -= data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = metadata, Response = info };
    }

    private static string? VideoState(JsonElement raw) => String(raw, "status")?.Trim().ToUpperInvariant();

    private static IEnumerable<string> VideoUrls(JsonElement raw) => Array(Property(raw, "data"))
        .Select(item => String(item, "url")).OfType<string>().Where(url => !string.IsNullOrWhiteSpace(url));

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement raw, string key)
        => NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(raw, key, VideoUrls(raw)));

    private static HeaderResponseData VideoResponse(HttpResponseMessage response, string model)
        => new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };

    private static VideoOperationStatusResult WaitOrFail(JsonElement raw, HttpResponseMessage response, string model, string key)
    {
        var safe = NativeMediaOptions.SafeMediaResult(raw, key, VideoUrls(raw));
        var metadata = NativeMediaOptions.Metadata(Id, safe);
        var info = VideoResponse(response, model);
        return VideoState(raw) is "FAILED" or "CANCELED" or "CANCELLED"
            ? new VideoOperationErrorResult { Error = String(safe, "error") ?? "ModelMax video generation failed.", ProviderMetadata = metadata, Response = info }
            : new VideoOperationPendingResult { ProviderMetadata = metadata, Response = info, Warnings = [] };
    }

    private static bool ValidSegment(string? value) => value is { Length: > 0 and <= 512 }
        && !string.IsNullOrWhiteSpace(value) && !value.Split('/').Any(part => part is "" or "." or "..")
        && !value.Any(ch => char.IsControl(ch) || ch is '\\' or '%' or '?' or '#');

    private static string VideoImage(VideoFile image)
    {
        var input = (image is VideoFileUrl url ? url.Url : image.Data)?.Trim();
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0)
            return input!;
        if (input?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) == true && input.IndexOf(',') is var comma && comma >= 0
            && input[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) input = input[(comma + 1)..];
        return input is { Length: > 0 } && System.Buffers.Text.Base64.IsValid(input) ? input
            : throw new ProviderRequestException("ModelMax requires a URL or base64 image input.");
    }

    private sealed record VideoJob(string Id, string Model);
}
