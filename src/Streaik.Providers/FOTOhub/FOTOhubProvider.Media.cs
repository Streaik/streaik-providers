using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.FOTOhub;

internal sealed partial class FOTOhubProvider : IImageModelRoutingProvider, IVideoProvider
{
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "stream", "headers" };

    private static string Source(string? url)
    {
        try
        {
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            if (!uri.IsLoopback && uri.Host.Contains('.') && !uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return url!;
        }
        catch (IOException) { }
        throw new ProviderRequestException("FOTOhub requires public HTTPS media URLs, not inline files.", 422);
    }

    private static string JobPath(string kind, string? job)
    {
        // Never send the bearer token to a poll_url supplied by an upstream response.
        if (string.IsNullOrEmpty(job) || job.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new JsonException("Invalid FOTOhub job ID.");
        return $"ai/generate/{kind}/{job}";
    }

    private async Task<JsonElement> SubmitAsync(string path, Dictionary<string, JsonElement> body,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        client.Timeout = TimeSpan.FromMinutes(5);
        using var request = NativeHttp.Post(path, body, ChatAuth(), WithIdempotency(headers), Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, request, ct,
            raw => String(raw, "detail") ?? String(Property(raw, "detail"), "message"));
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private async Task<(JsonElement Result, decimal? Charge)> GenerateAsync(string kind, Dictionary<string, JsonElement> body,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        var first = await SubmitAsync("ai/generate/" + kind, body, headers, deadline.Token);
        var result = first;
        if (String(first, "status") is "processing" or "queued")
        {
            var path = JobPath(kind, String(first, "job_id"));
            using var client = CreateClient();
            while (String(result, "status") is "processing" or "queued")
            {
                await Task.Delay(TimeSpan.FromSeconds(5), deadline.Token);
                result = await NativeHttp.GetAsync<JsonElement>(client, path, ChatAuth(), deadline.Token);
            }
            if (String(result, "status") is not ("failed" or "completed")) throw new JsonException("Unknown FOTOhub job status.");
        }
        if (String(result, "status") == "failed") throw new ProviderRequestException(Failure(result), 502);
        return (result, Charge(result) ?? Charge(first));
    }

    private static string Failure(JsonElement result) => (String(result, "error") ?? "FOTOhub generation failed.")
        + (Property(result, "refunded").ValueKind == JsonValueKind.True ? " Refunded." : "");

    internal static JsonElement? MediaUsage(Dictionary<string, JsonElement>? metadata)
    {
        var raw = metadata?.GetValueOrDefault(Id) ?? default;
        return NativeUsage(raw) ?? UsageCounts(raw, "duration", "minutes_billed", "characters_processed");
    }

    private static Dictionary<string, JsonElement> Details(JsonElement raw, decimal? cost)
    {
        // Keep job and usage information, not wallet data or temporary signed asset URLs.
        var fields = raw.EnumerateObject().Where(p => p.Name is "model" or "requested_model" or "job_id" or "status" or "progress"
            or "duration" or "resolution" or "usage" or "minutes_billed" or "words" or "language" or "refunded" or "voice"
            or "format" or "characters_processed" or "transcript" or "title").ToDictionary(p => p.Name, p => p.Value);
        var result = Metadata(Id, fields);
        if (cost.HasValue) Set(result, "gateway", new { cost });
        return result;
    }

    // Media tariffs do not belong in ModelPricing's token fields. Only use unambiguous units
    // from a previously discovered catalog when a finished operation has no actual charge.
    private decimal? Estimate(string model, JsonElement result, int? images = null)
    {
        if (!cache.TryGetValue((Id, "models"), out JsonElement rows) || Property(result, "refunded_usd").ValueKind != JsonValueKind.Undefined) return null;
        foreach (var row in Array(rows))
        {
            if (String(row, "id") != model || Amount(Property(row, "request_price")) is not { } rate
                || Property(row, "price_tiers_usd").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) continue;
            return String(row, "price_unit") switch
            {
                "image" => rate * images,
                "second" => rate * Amount(Property(result, "duration")),
                "minute" => rate * Amount(Property(result, "minutes_billed")),
                "request" when images is null or 1 && model != "fotohub-music" => rate,
                _ => null
            };
        }
        return null;
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => await ResolveMediaTypeAsync(model, ct) == "image";

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true), headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Mask is not null || request.MaskFile is not null || request.ImageFiles?.Any() == true || request.Images?.Any() != true)
            throw new ProviderRequestException("FOTOhub reference generation requires HTTPS images without masks.", 422);
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        Set(body, "image_urls", request.Images.Select(image => Source(image.ImageUrl)).ToArray());
        return ImageAsync(body, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var links = StringOption(body, "response_format") == "url";
        foreach (var key in new[] { "response_format", "stream", "partial_images", "images", "image", "mask", "markup" }) body.Remove(key);
        if (body.Remove("n", out var n)) body.TryAdd("num_images", n);
        if (body.Remove("size", out var size) && size.GetString() is { } value && value != "auto")
        {
            if (value.Split('x') is [var w, var h] && int.TryParse(w, out var width) && int.TryParse(h, out var height))
            {
                Set(body, "width", width);
                Set(body, "height", height);
            }
            else Set(body, "image_size", value);
        }
        if (body.TryGetValue("image_urls", out var urls))
        {
            if (urls.ValueKind != JsonValueKind.Array) throw new ProviderRequestException("Expected image_urls array.");
            foreach (var url in urls.EnumerateArray()) Source(url.ValueKind == JsonValueKind.String ? url.GetString() : null);
        }
        var (raw, charge) = await GenerateAsync("image", body, headers, ct);
        var response = new OpenAIImagesResponse { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = [], AdditionalProperties = new() };
        using var assets = CreateClient(Assets);
        foreach (var entry in Array(Property(raw, "images")))
        {
            var url = (entry.ValueKind == JsonValueKind.String ? entry.GetString() : String(entry, "url")) ?? throw new JsonException("Missing image URL.");
            if (links)
            {
                PublicMediaDelivery.RequirePublicHttpsUri(url);
#pragma warning disable CS0618 // Explicit URL output on the compatible image route.
                response.Data.Add(new() { Url = url });
#pragma warning restore CS0618
                continue;
            }
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, "image/png", 20 * 1024 * 1024, ct);
            response.OutputFormat = mime[6..];
            response.Data.Add(new() { B64Json = data });
        }
        if (response.Data.Count == 0) throw new JsonException("Missing FOTOhub images.");
        var metadata = Details(raw, charge ?? Estimate(body["model"].GetString()!, raw, response.Data.Count));
        Set(response.AdditionalProperties, "providerMetadata", metadata);
        return response;
    }

    private sealed record VideoJob(string Model, string Job, decimal? Cost);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.N > 1 || request.Fps is not null || request.Seed is not null)
            throw new ProviderRequestException("FOTOhub requires one video and no frame rate or seed.", 422);
        var body = ReadScoped(Id, request.ProviderOptions, Controls);
        Set(body, "model", request.Model);
        Set(body, "prompt", request.Prompt);
        if (request.Duration is { } duration)
        {
            if (duration <= 0 || duration > int.MaxValue || duration != Math.Truncate(duration)) throw new ProviderRequestException("Duration must be a positive whole number.");
            Set(body, "duration", (int)duration);
        }
        if (request.Resolution is { } resolution) Set(body, "resolution", resolution);
        if (request.AspectRatio is { } ratio) Set(body, "aspect_ratio", ratio);
        if (request.GenerateAudio is { } sound) Set(body, "generate_audio", sound);
        var first = request.FrameImages?.FirstOrDefault(f => f.FrameType == "first_frame")?.Image ?? request.Image;
        var last = request.FrameImages?.FirstOrDefault(f => f.FrameType == "last_frame")?.Image;
        if (first is not null) Set(body, "image_url", Frame(first));
        if (last is not null) Set(body, "last_frame_url", Frame(last));
        if (request.InputReferences?.Any() == true) Set(body, "reference_images", request.InputReferences.Select(Frame).ToArray());
        var raw = await SubmitAsync("ai/generate/video", body, headers, ct);
        if (String(raw, "status") == "failed") throw new ProviderRequestException(Failure(raw), 502);
        var job = String(raw, "job_id") ?? throw new JsonException("Missing FOTOhub video job.");
        return new() { Operation = JsonSerializer.Serialize(new VideoJob(request.Model, job, Charge(raw)), Json),
            ProviderMetadata = Details(raw, Charge(raw)), Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow } };

        static string Frame(VideoFile file) => Source((file as VideoFileUrl)?.Url);
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<VideoJob>(operation, Json) ?? throw new ProviderRequestException("Invalid video operation.");
        using var client = CreateClient();
        var raw = await NativeHttp.GetAsync<JsonElement>(client, JobPath("video", job.Job), ChatAuth(), ct);
        var info = new HeaderResponseData { ModelId = job.Model, Timestamp = DateTime.UtcNow };
        switch (String(raw, "status"))
        {
            case "queued" or "processing": return new VideoOperationPendingResult { Response = info, ProviderMetadata = Details(raw, null) };
            case "failed": return new VideoOperationErrorResult { Response = info, Error = Failure(raw), ProviderMetadata = Details(raw,
                Property(raw, "refunded").ValueKind == JsonValueKind.True ? 0m : null) };
            case "completed": break;
            default: throw new JsonException("Unknown video job status.");
        }
        var url = String(raw, "video_url") ?? throw new JsonException("Missing video URL.");
        using var assets = CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, "video/mp4", 64 * 1024 * 1024, ct);
        return new VideoOperationCompletedResult { Videos = [new() { Data = data, MediaType = mime }], Response = info,
            ProviderMetadata = Details(raw, Charge(raw) ?? job.Cost ?? Estimate(job.Model, raw)) };
    }
}
