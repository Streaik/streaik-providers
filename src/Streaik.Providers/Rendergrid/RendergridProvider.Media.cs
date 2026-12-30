using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class RendergridProvider : IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    internal int PollSeconds { get; private set; } = 5;
    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request, null, headers, ct);
    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(null, request, headers, ct);
    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data!) yield return CompletedImage(result, false, image.B64Json!);
    }
    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var image in result.Data!) yield return CompletedImage(result, true, image.B64Json!);
    }

    private async Task<string> UploadAsync(HttpClient client, string data, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("image"), "kind");
        AddDataImage(form, "file", data);
        var file = await JsonAsync<JsonElement>(client, HttpMethod.Post, Media + "uploads", form, "Bearer", ApiKey(), MediaJob.EmptyHeaders, ct);
        return String(file, "file_id") ?? throw new JsonException("Missing Rendergrid image upload ID.");
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(OpenAIImageGenerationRequest? generate, OpenAIImageEditRequest? edit,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = generate?.Model ?? edit!.Model;
        var body = MediaJob.ImageOptions(Id, generate, edit);
        Set(body, "model", model);
        if ((generate?.N ?? edit?.N) is { } n) NativeVideoMedia.Default(body, "n", n);
        if ((generate?.OutputFormat ?? edit?.OutputFormat) is { } format) NativeVideoMedia.Default(body, "output_format", format);
        if ((generate?.FrameCount ?? edit?.FrameCount) is { } frames) Set(body, "frame_count", frames);
        if ((generate?.FrameDurationMs ?? edit?.FrameDurationMs) is { } ms) Set(body, "frame_duration_ms", ms);
        if ((generate?.OutputCompression ?? edit?.OutputCompression) is { } compression) Set(body, "output_compression", compression);
        if ((generate?.Size ?? edit?.Size) is { } size && size != "auto" && model == "nano-banana-3") Set(body, "size", size);
        if (StringOption(body, "task") == "upscale") { body.Remove("prompt"); body.Remove("aspect_ratio"); }
        else if (!body.ContainsKey("prompt")) throw new ProviderRequestException("Rendergrid requires an image prompt.");
        using var client = CreateClient();
        var urls = new List<string>();
        var ids = new List<string>();
        foreach (var file in edit?.Images ?? [])
        {
            if (file.FileId != null) ids.Add(file.FileId);
            else if (file.ImageUrl is { } url && url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) ids.Add(await UploadAsync(client, url, ct));
            else urls.Add(file.ImageUrl ?? throw new ProviderRequestException("Missing image reference."));
        }
        foreach (var file in edit?.ImageFiles ?? []) ids.Add(await UploadAsync(client, await MediaJob.InlineAsync(file, ct), ct));
        if (ids.Count + urls.Count > 0 && (body.ContainsKey("image_file_id") || body.ContainsKey("image_file_ids") || body.ContainsKey("image_urls")) ||
            ids.Count > 0 && urls.Count > 0) throw new ProviderRequestException("Use one Rendergrid image reference family.");
        if (ids.Count > 0) Set(body, "image_file_ids", ids);
        if (urls.Count > 0) Set(body, "image_urls", urls);
        if (edit?.Mask != null || edit?.MaskFile != null)
        {
            if (model != "nano-banana-3" || body.ContainsKey("mask_file_id") || body.ContainsKey("mask_url"))
                throw new ProviderRequestException("Use one mask with nano-banana-3.", 422);
            if (edit.Mask?.FileId is { } mask) Set(body, "mask_file_id", mask);
            else
            {
                var input = edit.MaskFile != null ? await MediaJob.InlineAsync(edit.MaskFile, ct) : edit.Mask?.ImageUrl ?? throw new ProviderRequestException("Missing mask.");
                if (input.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) Set(body, "mask_file_id", await UploadAsync(client, input, ct));
                else Set(body, "mask_url", input);
            }
        }
        using var post = MediaJob.Submit(Media + "images/generate", body, ApiKey(), headers, "X-Idempotency-Key");
        using var accepted = await NativeHttp.SendAsync(client, post, ct);
        var creation = await NativeHttp.ReadAsync<JsonElement>(accepted, Json, ct);
        var first = MediaJob.JobId(creation);
        var jobs = Array(Property(creation, "request_ids")).Select(x => x.GetString()!).ToArray();
        if (jobs.Length == 0) jobs = [first];
        if (jobs.Length > 10 || jobs[0] != first || jobs.Any(id => !NativeVideoMedia.ValidId(id)) || jobs.Distinct().Count() != jobs.Length)
            throw new JsonException("Invalid Rendergrid creation IDs.");
        if (String(creation, "status") == "failed") throw new ProviderRequestException(NativeVideoMedia.Failure(creation, ApiKey(), "Rendergrid creation failed."), 502);
        var interval = TimeSpan.FromSeconds(5);
        var results = await Task.WhenAll(jobs.Select(id => InferenceJob.WaitAsync(client, accepted, Id, ApiKey(), MediaJob.EmptyHeaders,
            Media + "creations/" + id, "completed", interval, ct, requireStatus: true, minimumInterval: interval, retryServerErrors: true)));
        var output = results.SelectMany(job => Array(Property(job.Body, "result_urls"))).Select(url => url.GetString()!).ToArray();
        var cost = ReportedProviderCost.Amount(Property(creation, "cost")) * jobs.Length;
        var usage = JsonSerializer.SerializeToElement(new { cost, generated_images = output.Length }, Json);
        var details = JsonSerializer.SerializeToElement(new { creation, results = results.Select(job => job.Body), usage }, Json);
        var privateUrls = output.Concat(results.SelectMany(job => Array(Property(job.Body, "frame_urls")).Select(url => url.GetString()!)))
            .Concat(results.Select(job => String(job.Body, "svg_url") ?? ""));
        using var assets = CreateClient(Assets);
        return await MediaJob.ImagesAsync(assets, Id, output, SafeMediaResult(details, ApiKey(), privateUrls), usage, cost, ct);
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = MediaJob.VideoOptions(Id, request, "audio");
        Set(body, "model", request.Model);
        if (request.Fps != null) throw new ProviderRequestException("Rendergrid video does not accept a frame rate.", 422);
        using var client = CreateClient();
        var refs = new Dictionary<string, JsonArray>();
        foreach (var (file, family, role) in MediaJob.References(request))
        {
            var input = NativeVideoMedia.Input(file, family, family == "image");
            var field = family + "s";
            if (!refs.TryGetValue(field, out var list)) refs[field] = list = body.TryGetValue(field, out var existing) ? JsonArray.Create(existing)! : new();
            var item = new JsonObject { ["role"] = role };
            if (input.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) item["upload_id"] = await UploadAsync(client, input, ct);
            else item["url"] = input;
            list.Add(item);
            if (role == "reference") NativeVideoMedia.Default(body, "task", "reference");
        }
        foreach (var (field, values) in refs) Set(body, field, values);
        using var post = MediaJob.Submit(Media + "videos/generate", body, ApiKey(), headers, "X-Idempotency-Key");
        using var response = await NativeHttp.SendAsync(client, post, ct);
        PollSeconds = MediaJob.PollSeconds(response, 5);
        var job = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var id = MediaJob.JobId(job);
        if (String(job, "status") == "failed") throw new ProviderRequestException(NativeVideoMedia.Failure(job, ApiKey(), "Rendergrid creation failed."), 502);
        var fixedPrice = !body.ContainsKey("videos") && StringOption(body, "duration") != "auto" ? ReportedProviderCost.Amount(Property(job, "cost")) : null;
        return new() { Operation = fixedPrice is { } price ? FormattableString.Invariant($"{id}:{price}") : id,
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow }, ProviderMetadata = Metadata(Id, SafeResult(job, ApiKey())) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var pieces = operation.Split(':', 2);
        if (!NativeVideoMedia.ValidId(pieces[0])) throw new ProviderRequestException("Invalid Rendergrid creation ID.");
        using var client = CreateClient();
        var (job, delay) = await MediaJob.VideoStatusAsync(client, Media + "creations/" + pieces[0], ApiKey(), 5, ct, retryServerErrors: true);
        PollSeconds = delay;
        var video = Property(job, "video");
        var urls = Array(Property(job, "result_urls")).Select(v => v.GetString()!).ToArray();
        VideoOperationStatusResult result;
        decimal? cost = null;
        if (job.ValueKind == JsonValueKind.Undefined || String(job, "status") is "queued" or "processing") result = new VideoOperationPendingResult();
        else if (String(job, "status") == "failed") result = new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(job, ApiKey(), "Rendergrid video failed.") };
        else if (String(job, "status") == "completed" && urls.Length > 0)
        {
            using var assets = CreateClient(Assets);
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, urls[0], String(video, "format") == "mov" ? "video/quicktime" : "video/mp4", NativeVideoMedia.InlineLimit, ct);
            result = NativeVideoMedia.Completed(data, mime);
            cost = ReportedProviderCost.Amount(Property(video, "final_cost")) ?? (pieces.Length == 2 ? ReportedProviderCost.Amount(JsonSerializer.SerializeToElement(pieces[1])) : null);
        }
        else throw new JsonException("Unexpected Rendergrid video status or missing output.");
        result.Response = new() { Timestamp = DateTime.UtcNow };
        if (job.ValueKind == JsonValueKind.Object) result.ProviderMetadata = ReportedProviderCost.Attach(Metadata(Id,
            SafeMediaResult(job, ApiKey(), urls.Append(String(video, "last_frame_url") ?? ""))), cost);
        return result;
    }
}
