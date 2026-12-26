using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class InferwayProvider : IImageProvider, IVideoProvider
{
    private const string Idempotency = "Idempotency-Key";
    internal static readonly TimeSpan VideoPollInterval = TimeSpan.FromSeconds(15);
    private static readonly IReadOnlySet<string> ImageOverrides = new HashSet<string>(StringComparer.Ordinal)
        { "n", "size", "response_format" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var product = await RequireMediaAsync(request.Model, "image", ct);
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: ImageOverrides);
        var n = payload.GetValueOrDefault("n");
        if (n.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            && (n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var count) || count is < 1 or > 4))
            throw new ProviderRequestException("Inferway generates between one and four images per request.", 422);
        var size = payload.GetValueOrDefault("size");
        var sizes = Array(Property(Property(product, "capability_profile"), "sizes")).Select(PairSize).OfType<string>().ToArray();
        if (size.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            && (size.ValueKind != JsonValueKind.String || sizes.Length > 0 && !sizes.Contains(size.GetString())))
            throw new ProviderRequestException("The requested image size is not supported by this Inferway model.", 422);
        var format = payload.GetValueOrDefault("response_format");
        if (format.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            && (format.ValueKind != JsonValueKind.String || format.GetString() is not ("url" or "b64_json")))
            throw new ProviderRequestException("Inferway image response format must be url or b64_json.", 422);
        var urlOutput = format.ValueKind == JsonValueKind.String && format.GetString() == "url";
        if (payload.GetValueOrDefault("stream").ValueKind == JsonValueKind.True)
            throw new ProviderRequestException("Inferway image generation does not stream.", 422);
        payload.Remove("stream");
        payload.Remove("partial_images");
        NativeMediaOptions.Set(payload, "response_format", urlOutput ? "url" : "b64_json");
        var key = ApiKey();
        using var client = CreateClient();
        using var outbound = NativeHttp.Post("images/generations", payload, Bearer(key), SubmissionHeaders(headers), Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var fallback = String(Property(product, "capability_profile"), "output_mime_type") is "image/jpeg" ? "jpeg" : "png";
        var result = CompatibleImageGeneration.ReadResult(body, Id, fallback, wrapProviderMetadata: true);
        if (!urlOutput)
        {
            using var delivery = CreateClient(Assets);
            using var deadline = AssetDeadline(ct);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, deadline.Token);
        }
        else
        {
#pragma warning disable CS0618 // The caller explicitly requested the legacy URL response format.
            foreach (var image in result.Data!) _ = PublicMediaDelivery.RequirePublicHttpsUri(image.Url);
#pragma warning restore CS0618
        }
        var metadata = result.AdditionalProperties!["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>(Json)!;
        var native = ToObject(metadata[Id]);
        native["delivered_images"] = result.Data!.Count;
        if (response.Headers.TryGetValues("X-Inferway-Images-Missing", out var values) && int.TryParse(values.FirstOrDefault(), out var missing) && missing > 0)
            native["images_missing"] = missing;
        native["catalog_pricing"] = CatalogMediaPricing(product);
        metadata[Id] = JsonSerializer.SerializeToElement(native, Json);
        result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(metadata, Json);
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Inferway image editing is not supported.", 422);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Image is not null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true
            || request.GenerateAudio is not null || request.Fps is not null || request.N is not (null or 1))
            throw new ProviderRequestException("Inferway currently supports single text-to-video requests only.", 422);
        var product = await RequireMediaAsync(request.Model, "video", ct);
        var profile = Property(product, "capability_profile");
        var options = NativeMediaOptions.Read(Id, request.ProviderOptions, new HashSet<string>(StringComparer.Ordinal));
        if (options.Keys.Any(field => field is not ("duration_seconds" or "aspect_ratio" or "width" or "height" or "seed")))
            throw new ProviderRequestException("Unsupported Inferway text-to-video option.", 422);
        var payload = new JsonObject { ["op"] = "create", ["mode"] = "background", ["model"] = request.Model, ["prompt"] = request.Prompt };
        foreach (var (field, value) in options)
            if (value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) payload[field] = Copy(value);
        if (request.Duration is { } duration) payload["duration_seconds"] ??= duration;
        if (request.AspectRatio is { } ratio) payload["aspect_ratio"] ??= ratio;
        if (request.Seed is { } seed) payload["seed"] ??= seed;
        if (request.Resolution is { } resolution)
        {
            if (payload.ContainsKey("width") || payload.ContainsKey("height") || !TrySize(resolution, out var width, out var height))
                throw new ProviderRequestException("Inferway resolution must be a width x height pair.", 422);
            payload["width"] = width;
            payload["height"] = height;
        }
        ValidateVideoFields(payload, profile);
        using var client = CreateClient();
        var key = ApiKey();
        var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, "interactions", payload, Bearer(key), SubmissionHeaders(headers), Json, ct);
        if (String(body, "id") is not { Length: > 0 } id || id.Length > 512 || id.Contains(key, StringComparison.Ordinal))
            throw new JsonException("Inferway returned no valid interaction ID.");
        var native = VideoMetadata(body, key);
        native["catalog_pricing"] = CatalogMediaPricing(product);
        return new() { Operation = id, ProviderMetadata = NativeMediaOptions.Metadata(Id, native),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders)
                .Where(header => header.Value is not null && !header.Value.Contains(key, StringComparison.Ordinal))
                .ToDictionary(header => header.Key, header => header.Value!, StringComparer.OrdinalIgnoreCase) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            // Both the normal read and a signed-link refresh are status operations, never new submissions.
            using var outbound = NativeHttp.Post("interactions", new { op = "get", interaction_id = operation }, Bearer(key),
                new Dictionary<string, string>(), Json, "application/json");
            using var response = await client.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, ct);
            var responseInfo = new HeaderResponseData { Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(response).Where(header => !header.Value.Contains(key, StringComparison.Ordinal))
                    .ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase) };
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                return new VideoOperationPendingResult { Response = responseInfo };
            await NativeHttp.EnsureSuccessAsync(response, outbound, client.DefaultRequestHeaders, ct);
            var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (String(body, "id") is { } returnedId && returnedId != operation) throw new JsonException("Inferway returned a different interaction.");
            var status = String(body, "status");
            var metadata = NativeMediaOptions.Metadata(Id, VideoMetadata(body, key));
            if (status is "queued" or "running") return new VideoOperationPendingResult { Response = responseInfo, ProviderMetadata = metadata };
            if (status is "failed" or "cancelled" or "expired" or "recovery_required")
                return new VideoOperationErrorResult { Response = responseInfo, ProviderMetadata = metadata, Error = $"Inferway video generation: {status}." };
            if (status != "succeeded") throw new JsonException("Unknown Inferway interaction status.");
            var url = String(Property(body, "result"), "download_url");
            if (url is null || url.Contains(key, StringComparison.Ordinal)) throw new JsonException("Inferway returned no valid video link.");
            using var delivery = CreateClient(Assets);
            using var deadline = AssetDeadline(ct);
            try
            {
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "video/mp4", 64 * 1024 * 1024, deadline.Token);
                return new VideoOperationCompletedResult { Response = responseInfo, ProviderMetadata = metadata,
                    Videos = [new() { Type = "base64", Data = data, MediaType = mime }] };
            }
            catch (HttpRequestException error) when (attempt == 0 && error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.Gone or HttpStatusCode.NotFound) { }
        }
        throw new IOException("Inferway video download link could not be refreshed.");
    }

    internal static TimeSpan VideoPollDelay(VideoOperationStatusResult status)
    {
        if (status.Response?.Headers?.TryGetValue("Retry-After", out var header) == true && RetryConditionHeaderValue.TryParse(header, out var retry))
        {
            var wait = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow;
            if (wait is { } delay) return TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, 60));
        }
        return VideoPollInterval;
    }

    private static void ValidateVideoFields(JsonObject payload, JsonElement profile)
    {
        foreach (var (field, value) in payload)
        {
            if (field is "op" or "mode" or "model") continue;
            if (!Contains(profile, "user_fields", field)) throw new ProviderRequestException($"This Inferway video model does not accept {field}.", 422);
            if (field == "prompt" && string.IsNullOrWhiteSpace(value?.GetValue<string>())) throw new ProviderRequestException("A video prompt is required.", 422);
            if (field == "aspect_ratio" && (value is not JsonValue ratio || !ratio.TryGetValue<string>(out var text) || !Contains(profile, "aspect_ratios", text)))
                throw new ProviderRequestException("The aspect ratio is not supported by this Inferway video model.", 422);
            if (field == "duration_seconds" && (value is null || !decimal.TryParse(value.ToJsonString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var seconds) || !Array(Property(profile, "duration_seconds"))
                    .Any(item => item.ValueKind == JsonValueKind.Number && item.TryGetDecimal(out var allowed) && allowed == seconds)))
                throw new ProviderRequestException("The duration is not supported by this Inferway video model.", 422);
        }
        if (payload.ContainsKey("width") || payload.ContainsKey("height"))
        {
            if (!TrySize($"{payload["width"]?.ToJsonString()}x{payload["height"]?.ToJsonString()}", out var w, out var h)
                || !Array(Property(profile, "sizes")).Any(pair => PairSize(pair) == $"{w}x{h}"))
                throw new ProviderRequestException("The dimensions are not supported by this Inferway video model.", 422);
        }
    }

    private static string? PairSize(JsonElement pair) => pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2
        && pair[0].ValueKind == JsonValueKind.Number && pair[1].ValueKind == JsonValueKind.Number ? $"{pair[0]}x{pair[1]}" : null;

    private static bool TrySize(string text, out int width, out int height)
    {
        width = height = 0;
        var pair = text.Split('x');
        return pair.Length == 2 && int.TryParse(pair[0], out width) && int.TryParse(pair[1], out height) && width > 0 && height > 0;
    }

    private static Dictionary<string, string> SubmissionHeaders(IReadOnlyDictionary<string, string> headers)
    {
        var value = headers.FirstOrDefault(pair => pair.Key.Equals(Idempotency, StringComparison.OrdinalIgnoreCase)).Value;
        if (value is not null && (value.Length is < 1 or > 255 || value.Any(c => c is < '!' or > '~')))
            throw new ProviderRequestException("Invalid Idempotency-Key.", 422);
        return new(StringComparer.OrdinalIgnoreCase) { [Idempotency] = value ?? Guid.NewGuid().ToString("N") };
    }

    private static CancellationTokenSource AssetDeadline(CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        return deadline;
    }

    private static JsonObject VideoMetadata(JsonElement body, string key)
    {
        var value = ToObject(NativeMediaOptions.SafeResult(body, key));
        if (value["result"] is JsonObject result) result.Remove("download_url");
        return value;
    }

    private static JsonNode? CatalogMediaPricing(JsonElement product)
    {
        var pricing = Property(product, "pricing");
        if (pricing.ValueKind != JsonValueKind.Object) return null;
        var rate = ToObject(pricing);
        foreach (var field in new[] { "billable_unit", "currency", "price_version_id" })
            if (!rate.ContainsKey(field) && String(product, field) is { } value) rate[field] = value;
        return rate;
    }
}
