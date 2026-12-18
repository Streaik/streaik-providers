using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class LumenfallProvider
{
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "operation", "id", "request_id", "image", "inputReferences", "frameImages", "duration", "dryRun" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("Lumenfall video generation requires a prompt.");
        if (request.ProviderOptions?.GetValueOrDefault(Id) is { ValueKind: JsonValueKind.Object } native
            && native.EnumerateObject().Any(field => field.Name.Equals("dryRun", StringComparison.OrdinalIgnoreCase)
                && (field.Value.ValueKind == JsonValueKind.True || field.Value.ValueKind == JsonValueKind.String
                    && bool.TryParse(field.Value.GetString(), out var dryRun) && dryRun)))
            throw new ProviderRequestException("dryRun does not create a pollable Lumenfall video operation.");

        List<object> warnings = [];
        if (request.Seed.HasValue) warnings.Add(new { type = "unsupported", feature = "seed" });
        if (request.Fps.HasValue) warnings.Add(new { type = "unsupported", feature = "fps" });
        var fields = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(fields, "model", request.Model);
        Set(fields, "prompt", request.Prompt);
        if (request.Duration is { } duration) Set(fields, "seconds", duration.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(request.Resolution)) Set(fields, "resolution", request.Resolution);
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) Set(fields, "aspect_ratio", request.AspectRatio);
        if (request.N is { } count)
        {
            var bounded = Math.Clamp(count, 1, 4);
            if (count != bounded) warnings.Add(new { type = "clamped", feature = "n", details = "Lumenfall supports 1 to 4 videos per request." });
            Set(fields, "n", bounded);
        }

        using var client = CreateClient();
        var key = ApiKey();
        using var response = await SendAsync(client, HttpMethod.Post, "videos", VideoContent(fields, request.Image), "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var operation = String(body, "id");
        if (!NativeVideoMedia.ValidId(operation)) throw new JsonException("Lumenfall returned no valid video ID.");
        return new() { Operation = operation!, Warnings = warnings, ProviderMetadata = Metadata(Id, SafeMediaResult(body, key, VideoUrls(body))),
            Response = VideoResponseInfo(response, body, request.Model) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid Lumenfall video ID.");
        using var client = CreateClient();
        var key = ApiKey();
        using var response = await SendAsync(client, HttpMethod.Get, "videos/" + Uri.EscapeDataString(operation), null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var urls = VideoUrls(body).Distinct(StringComparer.Ordinal).ToArray();
        var safe = SafeMediaResult(body, key, urls);
        var metadata = Metadata(Id, safe);
        var info = VideoResponseInfo(response, body, String(body, "model") ?? Id);
        var status = String(body, "status")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(status) || status is "failed" or "error" or "canceled" or "cancelled")
        {
            var failure = ProviderErrorText.Sanitize(String(safe, "message"), [key]) ?? "Lumenfall video generation failed.";
            return new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(safe, key, failure), Response = info, ProviderMetadata = metadata };
        }
        if (status != "completed") return new VideoOperationPendingResult { Response = info, ProviderMetadata = metadata };
        if (urls.Length == 0)
            return new VideoOperationErrorResult { Error = "Lumenfall completed the video without an output URL.", Response = info, ProviderMetadata = metadata };

        var remaining = NativeVideoMedia.InlineLimit;
        var videos = new List<VideoOperationVideoData>();
        using var delivery = CreateClient(Assets);
        foreach (var url in urls)
        {
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
            { ".webm" => "video/webm", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", _ => "video/mp4" };
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, remaining, ct);
            remaining -= data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = videos, Response = info, ProviderMetadata = metadata };
    }

    private static HttpContent VideoContent(Dictionary<string, JsonElement> fields, VideoFile? image)
    {
        if (image is null) return JsonContent.Create(fields, options: Json);
        var input = NativeVideoMedia.Input(image, "image", allowInline: true);
        var form = new MultipartFormDataContent();
        try
        {
            foreach (var (name, value) in fields)
                if (name.Equals("input_reference", StringComparison.OrdinalIgnoreCase)) AddReferences(value);
                else AddNativePart(form, name, value);
            if (input.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) AddDataImage(form, "input_reference", input);
            else form.Add(new StringContent(input), "input_reference");
            return form;
        }
        catch { form.Dispose(); throw; }

        void AddReferences(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Array)
                foreach (var reference in value.EnumerateArray()) AddReferences(reference);
            else if (value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == 1 && String(value, "image_url") is { } url)
                form.Add(new StringContent(url), "input_reference");
            else AddNativePart(form, "input_reference", value);
        }
    }

    private static IEnumerable<string> VideoUrls(JsonElement body)
    {
        if (String(body, "url") is { Length: > 0 } url) yield return url;
        var output = Property(body, "output");
        if (String(output, "url") is { Length: > 0 } single) yield return single;
        foreach (var item in Array(output).Concat(Array(Property(body, "data"))))
        {
            var itemUrl = item.ValueKind == JsonValueKind.String ? item.GetString() : String(item, "url");
            if (!string.IsNullOrWhiteSpace(itemUrl)) yield return itemUrl;
        }
    }

    private static HeaderResponseData VideoResponseInfo(HttpResponseMessage response, JsonElement body, string model)
    {
        var timestamp = DateTime.UtcNow;
        foreach (var name in new[] { "created_at", "created" })
            if (Property(body, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var unix)
                && unix is >= -62135596800 and <= 253402300799)
            {
                timestamp = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
                break;
            }
        return new() { ModelId = model, Timestamp = timestamp, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
    }
}
