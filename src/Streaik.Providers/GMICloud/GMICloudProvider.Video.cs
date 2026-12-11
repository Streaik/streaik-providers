using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.GMICloud;

internal sealed partial class GMICloudProvider
{
    private const string Requests = "requestqueue/apikey/requests", TokenPrefix = "gmiv1_";
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase) { "model", "request_id", "operation", "stream" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ReadScoped(Id, request.ProviderOptions, VideoControls);
        var payload = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (!string.IsNullOrWhiteSpace(request.Prompt)) Set(payload, "prompt", request.Prompt);
        var minimax = request.Model.EndsWith("MiniMax-H3", StringComparison.OrdinalIgnoreCase);
        if (request.Duration is { } duration) Set(payload, minimax ? "duration" : "durationSeconds", Convert.ToString(duration, CultureInfo.InvariantCulture));
        if (request.Resolution is { } resolution)
        {
            if (minimax) Set(payload, "resolution", resolution switch { "1280x720" => "768P", "1920x1080" => "2K", _ => resolution });
            else warnings.Add(new { type = "unsupported", feature = "resolution" });
        }
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) Set(payload, "aspectRatio", request.AspectRatio);
        if (request.Seed is { } seed) Set(payload, "seed", seed);
        if (request.Image is { } image) Set(payload, "image", Image(image));
        if (body.Remove("payload", out var native))
        {
            if (native.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("GMICloud video payload must be an object.");
            foreach (var (name, value) in ReadFlat(Id, native.EnumerateObject().ToDictionary(p => p.Name, p => p.Value), VideoControls))
                payload[name] = value;
        }
        if (string.IsNullOrWhiteSpace(request.Model) || !payload.ContainsKey("image") && !payload.ContainsKey("prompt"))
            throw new ProviderRequestException("GMICloud video requires a model and a prompt or image.");
        Set(body, "model", request.Model);
        Set(body, "payload", payload);
        var key = ApiKey();
        using var client = CreateClient(Console);
        using var outbound = NativeHttp.Post(Requests, body, Bearer(key), headers, Json, "application/json");
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var id = String(raw, "request_id");
        if (!ValidId(id)) throw new JsonException("GMICloud returned no valid video request ID.");
        return new() { Operation = TokenPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoOperation(id!, request.Model), Json)),
            Warnings = warnings, ProviderMetadata = VideoMetadata(raw, id!, key), Response = VideoResponse(request.Model, upstream) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var ticket = ParseOperation(operation);
        var key = ApiKey();
        using var client = CreateClient(Console);
        using var outbound = new HttpRequestMessage(HttpMethod.Get, $"{Requests}/{Uri.EscapeDataString(ticket.RequestId)}");
        Bearer(key)(outbound.Headers);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var response = VideoResponse(ticket.Model, upstream);
        var urls = VideoUrls(raw).Distinct(StringComparer.Ordinal).ToArray();
        var metadata = VideoMetadata(raw, ticket.RequestId, key, urls);
        var status = String(raw, "status")?.ToLowerInvariant();
        if (status is "failed" or "error" or "cancelled" or "canceled" or "rejected" or "expired")
            return new VideoOperationErrorResult { Error = $"GMICloud video operation {status}.", ProviderMetadata = metadata, Response = response };
        if (status is not ("success" or "finished" or "completed")) return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (urls.Length == 0)
            return new VideoOperationErrorResult { Error = "GMICloud completed without a video URL.", ProviderMetadata = metadata, Response = response };
        using var assets = CreateClient(Assets);
        var url = urls[0];
        var mime = Path.GetExtension(PublicMediaDelivery.RequirePublicHttpsUri(url).AbsolutePath).ToLowerInvariant() switch
        { ".webm" => "video/webm", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", _ => "video/mp4" };
        var video = await PublicMediaDelivery.DownloadAsync(assets, url, mime, VideoLimit, ct);
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = video.Data, MediaType = video.Mime }],
            ProviderMetadata = metadata, Response = response };
    }

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement raw, string id, string key, string[]? urls = null)
        => Metadata(Id, new { requestId = id, status = String(raw, "status"), request = SafeMediaResult(raw, key, urls ?? VideoUrls(raw)) });

    private static HeaderResponseData VideoResponse(string model, HttpResponseMessage response)
        => new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };

    private static IEnumerable<string> VideoUrls(JsonElement raw)
    {
        var outcome = Property(raw, "outcome");
        foreach (var node in new[] { outcome, raw })
        {
            if (String(node, "video_url") is { Length: > 0 } url) yield return url;
            if (String(node, "videoUrl") is { Length: > 0 } camel) yield return camel;
            foreach (var media in Array(Property(node, "media_urls")))
                if (String(media, "url") is { Length: > 0 } source) yield return source;
        }
    }

    private static string Image(VideoFile image)
    {
        if (image is VideoFileUrl { Url.Length: > 0 } url) return url.Url;
        if (image.MediaType is not { } mime || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || image.Data is not { Length: > 0 } data) throw new ProviderRequestException("GMICloud requires an image URL or inline image data.");
        return data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || data.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? data : $"data:{mime};base64,{data}";
    }

    private static VideoOperation ParseOperation(string operation)
    {
        if (operation.Length <= 2048 && operation.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            try
            {
                if (JsonSerializer.Deserialize<VideoOperation>(Base64Url.DecodeFromChars(operation.AsSpan(TokenPrefix.Length)), Json) is { } value
                    && ValidId(value.RequestId) && value.Model is { Length: > 0 and <= 512 } && !value.Model.Any(char.IsControl)) return value;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        }
        throw new ProviderRequestException("Invalid GMICloud video operation.");
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 256 } && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private sealed record VideoOperation(string RequestId, string Model);
}
