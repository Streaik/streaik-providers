using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers;

internal sealed partial class CicoraProvider
{
    private static string JobId(JsonElement body) => String(body, "id") is { } id && ValidId(id) ? id : throw new JsonException("Invalid Cicora job ID.");

    private async Task<JsonElement> StatusAsync(HttpClient client, string path, string id, CancellationToken ct)
    {
        if (!ValidId(id)) throw new ProviderRequestException("Invalid Cicora job ID.");
        var result = SafeResult(await NativeHttp.GetAsync<JsonElement>(client, $"{path}/{id}", Bearer(ApiKey()), ct), ApiKey());
        if (JobId(result) != id) throw new JsonException("Cicora returned a different job ID.");
        return result;
    }

    // Admission and polling are separate: after admission only GETs may be repeated.
    private async Task<JsonElement> PollAsync(HttpClient client, string path, Dictionary<string, JsonElement> body,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var id = StringOption(body, "job_id");
        if (id == null)
        {
            var (accepted, _) = await NativeHttp.PostJsonAsync(client, path, body, Bearer(ApiKey()), headers, Json, ct);
            id = JobId(accepted);
        }
        for (var attempt = 0; attempt < 360; attempt++)
        {
            if (attempt != 0) await Task.Delay(TimeSpan.FromSeconds(5), ct);
            var status = await StatusAsync(client, path, id, ct);
            switch (String(status, "status"))
            {
                case "pending" or "in_progress" or "QUEUED" or "RUNNING": continue;
                case "completed" or "COMPLETED" or "PARTIALLY_COMPLETED": return status;
                default: throw new ProviderRequestException($"Cicora job {id} failed: {String(status, "error_code") ?? String(status, "status")}", 502);
            }
        }
        throw new ProviderRequestException($"Cicora job {id} is still running. Resume using job_id.", 504);
    }

    // Construct the protected URL locally. Never send the workspace key to a URL in a job response.
    private async Task<(string Data, string Mime)> DownloadOutputAsync(HttpClient client, string path, int index, string family, CancellationToken ct)
    {
        if (index < 0) throw new JsonException("Invalid output index.");
        var query = family == "audio" ? "outputIndex" : "index";
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{path}/content?{query}={index}");
        request.Headers.Authorization = new("Bearer", ApiKey());
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        const int max = 256 * 1024 * 1024;
        if (family == "image" && (int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { IsAbsoluteUri: true } url)
        {
            using var delivery = CreateClient("cicora-delivery");
            return await PublicMediaDelivery.DownloadAsync(delivery, url.AbsoluteUri, "image/png", max, ct);
        }
        response.EnsureSuccessStatusCode();
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (mime?.StartsWith(family + "/", StringComparison.OrdinalIgnoreCase) != true) throw new IOException("Unexpected Cicora media type.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var bytes = await BoundedBytesAsync(stream, max, ct);
        if (bytes.Count == 0) throw new IOException("Empty Cicora result.");
        return (Convert.ToBase64String(bytes.AsSpan()), mime);
    }

    internal async Task<(List<object> Audio, Dictionary<string, JsonElement> Metadata)> MusicAsync(string model, string prompt,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ReadScoped(Id, options, new HashSet<string> { "model" });
        Set(fields, "model", model);
        if (!fields.ContainsKey("composition") && !fields.ContainsKey("lyrics")) Default(fields, "prompt", prompt);
        using var client = CreateClient();
        const string path = "audio/music/jobs";
        var job = await PollAsync(client, path, fields, headers, ct);
        var audio = new List<object>();
        foreach (var track in Array(Property(job, "outputs")))
        {
            var (data, mimeType) = await DownloadOutputAsync(client, $"{path}/{JobId(job)}", track.GetProperty("index").GetInt32(), "audio", ct);
            audio.Add(new { type = "audio", data, mimeType });
        }
        if (audio.Count == 0) throw new JsonException("No Cicora tracks.");
        var cost = ReportedProviderCost.Amount(Property(Property(job, "charge"), "amount"));
        return (audio, ReportedProviderCost.Attach(Metadata(Id, job), cost)!);
    }

    private static object Reference(VideoFile file, string? frame = null)
    {
        var family = frame != null ? "image" : Family(file);
        if (family is not ("image" or "audio" or "video")) throw new ProviderRequestException("Specify a reference media type.");
        var url = Input(file, family, false);
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("Cicora requires HTTPS references.");
        var type = family + "_url";
        var item = new Dictionary<string, object> { ["type"] = type, [type] = new { url } };
        if (frame != null) item["frame_type"] = frame;
        return item;
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ReadScoped(Id, request.ProviderOptions, Controls);
        Set(body, "model", request.Model);
        if (request.Prompt != null) Set(body, "prompt", request.Prompt);
        if (request.Duration is { } duration) Default(body, "duration", duration);
        if (request.Resolution is { } size) Default(body, size.Contains('x') ? "size" : "resolution", size);
        if (request.AspectRatio is { } ratio) Default(body, "aspect_ratio", ratio);
        if (request.GenerateAudio is { } audio) Default(body, "generate_audio", audio);
        if (request.Seed is { } seed) Default(body, "seed", seed);
        if (request.FrameImages?.Any() == true) Default(body, "frame_images", request.FrameImages.Select(f => Reference(f.Image, f.FrameType)));
        else if (request.Image != null) Default(body, "frame_images", new[] { Reference(request.Image, "first_frame") });
        if (request.InputReferences?.Any() == true) Default(body, "input_references", request.InputReferences.Select(f => Reference(f)));
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "videos", body, Bearer(ApiKey()), headers, Json, ct);
        return new() { Operation = JobId(raw), Warnings = [], ProviderMetadata = Metadata(Id, SafeResult(raw, ApiKey())),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaderValues(upstream) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var raw = await StatusAsync(client, "videos", operation, ct);
        VideoOperationStatusResult result;
        decimal? cost = null;
        switch (String(raw, "status"))
        {
            case "pending" or "in_progress": result = new VideoOperationPendingResult(); break;
            case "failed" or "cancelled" or "expired": result = new VideoOperationErrorResult { Error = Failure(raw, ApiKey(), "Cicora video failed.") }; break;
            case "completed":
                var videos = new List<VideoOperationCompletedResult>();
                var count = Math.Max(1, Array(Property(raw, "unsigned_urls")).Count());
                for (var index = 0; index < count; index++)
                {
                    var (data, mime) = await DownloadOutputAsync(client, "videos/" + operation, index, "video", ct);
                    videos.Add(Completed(data, mime));
                }
                result = new VideoOperationCompletedResult { Videos = [.. videos.SelectMany(v => v.Videos)] };
                cost = ReportedProviderCost.Amount(Property(Property(raw, "usage"), "cost"));
                break;
            default: throw new JsonException("Unknown Cicora video status.");
        }
        result.ProviderMetadata = ReportedProviderCost.Attach(Metadata(Id, raw), cost);
        result.Response = new() { ModelId = String(raw, "model") ?? "", Timestamp = DateTime.UtcNow, Headers = new Dictionary<string, string>() };
        return result;
    }
}
