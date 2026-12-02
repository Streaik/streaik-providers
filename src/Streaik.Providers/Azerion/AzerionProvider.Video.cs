using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AzerionProvider
{
    private const string VideoPath = "contents/generations/tasks";
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "content" };
    private static readonly HashSet<string> PrivateVideoFields = new(StringComparer.OrdinalIgnoreCase)
        { "url", "video_url", "last_frame_url", "base64_encoded", "b64_json", "authorization", "apiKey", "api_key", "api-key", "x-api-key" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (IsVeo(request.Model)) throw new ProviderRequestException("Azerion does not expose this model through its video task API.", 422);
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls);
        var content = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.Prompt)) content.Add(new { type = "text", text = request.Prompt });
        if (request.Image is { } image) content.Add(ImageInput(image, null));
        foreach (var frame in request.FrameImages ?? []) content.Add(ImageInput(frame.Image, frame.FrameType));
        foreach (var reference in request.InputReferences ?? []) content.Add(ImageInput(reference, "reference_image"));
        if (content.Count == 0) throw new ProviderRequestException("Azerion video requires a prompt or reference media.");
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "content", content);
        if (request.Duration is { } duration) NativeMediaOptions.Set(payload, "duration", duration);
        if (request.Resolution is { Length: > 0 } resolution) NativeMediaOptions.Set(payload, "resolution", resolution);
        if (request.AspectRatio is { Length: > 0 } ratio) NativeMediaOptions.Set(payload, "ratio", ratio);
        if (request.GenerateAudio is { } audio) NativeMediaOptions.Set(payload, "generate_audio", audio);
        var warnings = new List<object>();
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.Seed is not null) warnings.Add(new { type = "unsupported", feature = "seed" });

        var key = ApiKey();
        using var client = CreateClient();
        var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, VideoPath, payload, Bearer(key), headers, Json, ct);
        var task = String(body, "id") ?? String(body, "task_id");
        if (!ValidTask(task)) throw new JsonException("Azerion returned no valid video task ID.");
        return new() { Operation = task!, Warnings = warnings, ProviderMetadata = VideoMetadata(body, key),
            Response = new() { ModelId = $"{Id}/{request.Model}", Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders).Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidTask(operation)) throw new ProviderRequestException("Invalid Azerion video task reference.");
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, $"{VideoPath}/{Uri.EscapeDataString(operation)}", null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var status = String(body, "status")?.ToLowerInvariant();
        var metadata = VideoMetadata(body, key);
        var info = new HeaderResponseData { ModelId = String(body, "model") is { } model ? $"{Id}/{model}" : Id,
            Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        if (status is "failed" or "error" or "cancelled" or "canceled" or "expired")
            return Error(ProviderErrorText.Sanitize(String(Property(body, "error"), "message") ?? String(body, "error") ?? String(body, "message"), [key])
                ?? $"Azerion video task status: {status}.");
        if (status is not ("succeeded" or "completed" or "success"))
            return new VideoOperationPendingResult { Response = info, ProviderMetadata = metadata };

        var videos = new List<VideoOperationVideoData>();
        using var delivery = CreateClient(Delivery);
        foreach (var (base64, url, mime) in VideoOutputs(body))
        {
            if (!string.IsNullOrWhiteSpace(base64))
            {
                if (base64.Length > 70 * 1024 * 1024) throw new JsonException("Azerion inline video exceeds the size limit.");
                videos.Add(new() { Type = "base64", Data = base64, MediaType = mime });
            }
            else if (url is not null)
            {
                var (content, mediaType) = await PublicMediaDelivery.DownloadAsync(delivery, url, mime, 50 * 1024 * 1024, ct);
                videos.Add(new() { Type = "base64", Data = content, MediaType = mediaType });
            }
        }
        return videos.Count == 0 ? Error("Azerion video task returned no video.")
            : new VideoOperationCompletedResult { Response = info, ProviderMetadata = metadata, Videos = videos };

        VideoOperationErrorResult Error(string error) => new() { Error = error, Response = info, ProviderMetadata = metadata };
    }

    private static bool ValidTask(string? value) => value is { Length: > 0 and <= 256 }
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    private static object ImageInput(VideoFile file, string? role)
    {
        var data = file is VideoFileUrl { Url: { Length: > 0 } url } ? url : file.Data;
        if (string.IsNullOrWhiteSpace(data)) throw new ProviderRequestException("Azerion requires video image data.");
        if (!(data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || data.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || data.StartsWith("http://", StringComparison.OrdinalIgnoreCase))) data = $"data:{file.MediaType ?? "image/png"};base64,{data}";
        return new { type = "image_url", image_url = new { url = data }, role };
    }

    private static IEnumerable<(string? Base64, string? Url, string Mime)> VideoOutputs(JsonElement body)
    {
        if (body.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in body.EnumerateArray())
                foreach (var result in VideoOutputs(child)) yield return result;
        }
        if (body.ValueKind != JsonValueKind.Object) yield break;
        var base64 = String(body, "base64_encoded") ?? String(body, "b64_json");
        var mime = String(body, "mime_type") ?? String(body, "media_type");
        var url = String(body, "video_url");
        var generic = String(body, "url");
        var path = Uri.TryCreate(generic, UriKind.Absolute, out var uri) ? uri.AbsolutePath : "";
        if (url is null && (mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true
            || Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".webm" or ".mov")) url = generic;
        if ((base64 is { Length: > 0 } || url is { Length: > 0 }) && (mime is null || mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)))
            yield return (base64, url, mime ?? (Path.GetExtension(path).ToLowerInvariant() switch { ".webm" => "video/webm", ".mov" => "video/quicktime", _ => "video/mp4" }));
        foreach (var field in body.EnumerateObject())
            foreach (var result in VideoOutputs(field.Value)) yield return result;
    }

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement body, string key)
    {
        var raw = ToObject(body);
        Redact(raw);
        return NativeMediaOptions.Metadata(Id, raw);

        void Redact(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                foreach (var (name, value) in obj.ToArray())
                    if (PrivateVideoFields.Contains(name) || ProviderErrorText.IsCredentialHeader(name)) obj.Remove(name);
                    else if (ContainsKey(value) is { } text) obj[name] = text.Replace(key, "[redacted]", StringComparison.Ordinal);
                    else Redact(value);
            }
            else if (node is JsonArray array)
                for (var i = 0; i < array.Count; i++)
                    if (ContainsKey(array[i]) is { } text) array[i] = text.Replace(key, "[redacted]", StringComparison.Ordinal);
                    else Redact(array[i]);
        }

        string? ContainsKey(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text)
            && text.Contains(key, StringComparison.Ordinal) ? text : null;
    }
}
