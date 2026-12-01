using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class BytePlusProvider
{
    private const string VideoPath = "contents/generations/tasks";
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase) { "model", "image_roles" };
    private static readonly HashSet<string> NoFields = [];

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        var payload = options.ToDictionary(x => x.Key, x => (object?)x.Value);
        var content = Array(options.GetValueOrDefault("content")).Select(x => (object)x).ToList();
        if (!string.IsNullOrWhiteSpace(request.Prompt)) content.Insert(0, new { type = "text", text = request.Prompt });
        if (request.Image is { } image) content.Add(ImageContent(VideoImage(image), null));
        foreach (var frame in request.FrameImages ?? [])
        {
            if (frame.FrameType is not ("first_frame" or "last_frame")) throw new ProviderRequestException("Unsupported BytePlus frame type.");
            content.Add(ImageContent(VideoImage(frame.Image), frame.FrameType));
        }
        foreach (var item in request.InputReferences ?? [])
            content.Add(ImageContent(VideoImage(item), "reference_image"));
        var roles = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, NoFields).GetValueOrDefault("image_roles");
        if (roles.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
            throw new ProviderRequestException("BytePlus image_roles must be an object.");
        foreach (var role in new[] { "first_frame", "last_frame" })
            if (String(roles, role) is { Length: > 0 } value) content.Add(ImageContent(value, role));
        foreach (var reference in Array(Property(roles, "reference_images")))
            if (reference.ValueKind == JsonValueKind.String && reference.GetString() is { Length: > 0 } url)
                content.Add(ImageContent(url, "reference_image"));
        if (content.Count == 0) throw new ProviderRequestException("BytePlus video requires a prompt or reference media.");
        payload["model"] = request.Model;
        payload["content"] = content;
        if (request.AspectRatio is { Length: > 0 } ratio) payload["ratio"] = ratio;
        if (request.Resolution is { Length: > 0 } resolution) payload["resolution"] = resolution;
        if (request.Duration is { } duration) payload["duration"] = duration;
        if (request.Seed is { } seed) payload["seed"] = seed;
        if (request.GenerateAudio is { } audio) payload["generate_audio"] = audio;
        var warnings = new List<object>();
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, VideoPath, payload, ChatAuth(), headers, Json, ct);
        var job = String(body, "id");
        if (!ValidJob(job)) throw new JsonException("BytePlus returned no valid video job ID.");
        return new() { Operation = job!, Warnings = warnings, ProviderMetadata = VideoMetadata(body),
            Response = new() { ModelId = $"{Id}/{request.Model}", Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidJob(operation)) throw new ProviderRequestException("Invalid BytePlus video job reference.");
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, $"{VideoPath}/{Uri.EscapeDataString(operation)}", null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var status = String(body, "status")?.ToLowerInvariant();
        var info = new HeaderResponseData { ModelId = String(body, "model") is { } model ? $"{Id}/{model}" : Id,
            Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var metadata = VideoMetadata(body);
        if (status is "queued" or "running" or "pending" or "processing")
            return new VideoOperationPendingResult { Response = info, ProviderMetadata = metadata };
        if (status != "succeeded")
            return Error(ProviderErrorText.Sanitize(String(Property(body, "error"), "message") ?? String(body, "error"), [key])
                ?? $"BytePlus video task status: {status ?? "unknown"}.");
        var url = String(Property(body, "content"), "video_url") ?? String(body, "video_url");
        if (string.IsNullOrWhiteSpace(url)) return Error("BytePlus video task returned no video URL.");
        using var delivery = CreateClient(Delivery);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "video/mp4", 50 * 1024 * 1024, ct);
        return new VideoOperationCompletedResult { Response = info, ProviderMetadata = metadata,
            Videos = [new() { Type = "base64", Data = data, MediaType = mime }] };

        VideoOperationErrorResult Error(string error) => new() { Error = error, Response = info, ProviderMetadata = metadata };
    }

    private static JsonElement SafeVideoBody(JsonElement body)
    {
        var raw = ToObject(body);
        // URLs can contain provider-signed credentials. Delivery uses a separate client without authorization.
        if (raw["content"] is System.Text.Json.Nodes.JsonObject content)
        {
            content.Remove("video_url");
            content.Remove("last_frame_url");
        }
        raw.Remove("video_url");
        raw.Remove("last_frame_url");
        return JsonSerializer.SerializeToElement(raw, Json);
    }

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement body) => NativeMediaOptions.Metadata(Id, SafeVideoBody(body));
    private static bool ValidJob(string? job) => job is { Length: > 0 and <= 256 } && job.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static object ImageContent(string url, string? role) => new { type = "image_url", image_url = new { url }, role };
    private static string VideoImage(VideoFile image)
        => image is VideoFileUrl { Url: { Length: > 0 } url } ? url
            : image.Data is not { Length: > 0 } data ? throw new ProviderRequestException("BytePlus requires video image data.")
            : data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? data
            : $"data:{image.MediaType ?? "image/png"};base64,{data}";
}
