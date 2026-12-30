using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class CuddlerProvider
{
    private const string ToolPath = "tools/jobs";
    internal int PollSeconds { get; private set; } = 2;

    private async Task<string> ReferenceAsync(string input, string family, bool studio, CancellationToken ct)
    {
        if (input.StartsWith("upl_", StringComparison.Ordinal) && NativeVideoMedia.ValidId(input)) return input;
        if (!studio && input.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return input;
        using var assets = clients.CreateClient(Assets);
        ArraySegment<byte> bytes;
        string mime;
        if (input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, input, family == "image" ? "image/png" : "video/mp4", NativeVideoMedia.InlineLimit, ct);
        }
        else
        {
            var comma = input.IndexOf(',');
            if (comma is < 14 or > 112 || !input.StartsWith($"data:{family}/", StringComparison.OrdinalIgnoreCase) ||
                !input[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) ||
                !System.Buffers.Text.Base64.IsValid(input.AsSpan(comma + 1), out var length) || length is 0 or > NativeVideoMedia.InlineLimit)
                throw new ProviderRequestException($"Expected a Cuddler upload, HTTPS URL or inline {family}.", 422);
            mime = input[5..(comma - 7)];
            bytes = Convert.FromBase64String(input[(comma + 1)..]);
        }
        using var client = clients.CreateClient(Id);
        var payload = new Dictionary<string, JsonElement> { ["kind"] = JsonSerializer.SerializeToElement(family),
            ["content_type"] = JsonSerializer.SerializeToElement(mime), ["bytes"] = JsonSerializer.SerializeToElement(bytes.Count) };
        using var start = MediaJob.Submit("uploads", payload, Key, MediaJob.EmptyHeaders);
        using var response = await NativeHttp.SendAsync(client, start, ct);
        var upload = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var id = MediaJob.JobId(upload);
        if (String(upload, "status") == "ready") return id;
        if (String(upload, "status") != "pending") throw new ProviderRequestException("Cuddler upload rejected or expired.", 422);
        using var put = new HttpRequestMessage(HttpMethod.Put, PublicMediaDelivery.RequirePublicHttpsUri(String(upload, "upload_url")))
            { Content = new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count) };
        if (Property(upload, "upload_headers") is { ValueKind: JsonValueKind.Object } signed)
            foreach (var field in signed.EnumerateObject())
            {
                var value = field.Value.GetString() ?? throw new JsonException("Missing signed upload header.");
                if (field.Name.ToLowerInvariant() is "host" or "authorization" or "cookie" or "proxy-authorization" || value.Contains(Key, StringComparison.Ordinal))
                    throw new JsonException("Invalid signed upload header.");
                if (field.Name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)) put.Content.Headers.Add(field.Name, value);
                else put.Headers.Add(field.Name, value);
            }
        using var sent = await assets.SendAsync(put, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!sent.IsSuccessStatusCode) throw new IOException("Cuddler upload failed.");
        var done = await JsonAsync<JsonElement>(client, HttpMethod.Post, $"uploads/{id}/complete", null, "Bearer", Key, MediaJob.EmptyHeaders, ct);
        if (String(done, "status") != "ready" || String(done, "id") != id) throw new ProviderRequestException("Cuddler upload was not accepted.", 422);
        return id;
    }

    private static void Studio(Dictionary<string, JsonElement> body, string tool, List<string> inputs)
    {
        if (inputs.Count + (body.ContainsKey("source") ? 1 : 0) != 1)
            throw new ProviderRequestException("Supply one Cuddler Studio source.", 422);
        if (inputs.Count == 1) Set(body, "source", new { upload_id = inputs[0] });
        Set(body, "tool", tool);
        foreach (var field in new[] { "prompt", "model", "duration", "aspect_ratio", "seed", "generate_audio", "background" }) body.Remove(field);
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request, null, headers, ct);
    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(null, request, headers, ct);
    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var item in result.Data!) yield return CompletedImage(result, false, item.B64Json!);
    }
    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var item in result.Data!) yield return CompletedImage(result, true, item.B64Json!);
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(OpenAIImageGenerationRequest? generate, OpenAIImageEditRequest? edit,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if ((generate?.N ?? edit?.N) > 1 || edit?.Mask != null || edit?.MaskFile != null)
            throw new ProviderRequestException("Cuddler accepts one image job and no mask.", 422);
        var model = generate?.Model ?? edit!.Model;
        var studio = ImageTool(model);
        var body = MediaJob.ImageOptions(Id, generate, edit);
        var inputs = new List<string>();
        foreach (var file in edit?.Images ?? []) inputs.Add(await ReferenceAsync(file.FileId ?? file.ImageUrl ?? "", "image", studio, ct));
        foreach (var file in edit?.ImageFiles ?? []) inputs.Add(await ReferenceAsync(await MediaJob.InlineAsync(file, ct), "image", studio, ct));
        if (studio) Studio(body, model, inputs);
        else
        {
            if (!body.ContainsKey("prompt")) throw new ProviderRequestException("Cuddler requires an image prompt.");
            Set(body, "model", model);
            Append(body, "reference_images", inputs);
        }
        var job = await RunAsync(studio ? ToolPath : "images", body, headers, ct);
        var output = Property(job, "output");
        var urls = Array(Property(output, "images")).Select(image => String(image, "url") ?? throw new JsonException("Missing Cuddler image.")).ToList();
        if (urls.Count == 0 && String(output, "url") is { } url) urls.Add(url);
        using var assets = clients.CreateClient(Assets);
        return await MediaJob.ImagesAsync(assets, Id, urls, Details(job), Property(job, "usage"), Cost(job), ct);
    }

    private static void Append(Dictionary<string, JsonElement> body, string name, List<string> values)
    {
        if (values.Count == 0) return;
        var prior = body.TryGetValue(name, out var input) ? input.Deserialize<List<string>>() : null;
        Set(body, name, (prior ?? []).Concat(values));
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var studio = request.Model == "video.upscale";
        var path = studio ? ToolPath : "videos";
        var body = MediaJob.VideoOptions(Id, request, "generate_audio");
        if (request.Fps is { } fps) NativeVideoMedia.Default(body, "fps", fps);
        var inputs = new Dictionary<string, List<string>>();
        foreach (var (file, family, role) in MediaJob.References(request))
        {
            if (studio && family != "video") throw new ProviderRequestException("Video upscaling requires a video source.", 422);
            var input = await ReferenceAsync(NativeVideoMedia.Input(file, family, true), family, studio, ct);
            if (role != "reference")
            {
                if (body.ContainsKey(role)) throw new ProviderRequestException("Duplicate video frame.");
                Set(body, role, input);
            }
            else
            {
                if (!inputs.TryGetValue(family, out var list)) inputs[family] = list = [];
                list.Add(input);
            }
        }
        if (studio) Studio(body, request.Model, inputs.GetValueOrDefault("video") ?? []);
        else
        {
            Set(body, "model", request.Model);
            if (!body.ContainsKey("from_preview")) NativeVideoMedia.Default(body, "duration", 5);
            foreach (var (family, list) in inputs) Append(body, $"reference_{family}s", list);
        }
        using var client = clients.CreateClient(Id);
        using var submit = MediaJob.Submit(path, body, Key, headers);
        using var accepted = await NativeHttp.SendAsync(client, submit, ct);
        var job = await NativeHttp.ReadAsync<JsonElement>(accepted, Json, ct);
        var id = MediaJob.JobId(job);
        if (String(job, "status") is "failed" or "canceled") throw new ProviderRequestException(NativeVideoMedia.Failure(job, Key, "Cuddler video failed."), 502);
        PollSeconds = PollAfter(job, MediaJob.PollSeconds(accepted, 2));
        return new() { Operation = id, ProviderMetadata = Metadata(Id, Details(job)), Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow } };
    }

    private static int PollAfter(JsonElement job, int delay) => Property(job, "poll_after_seconds") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var seconds)
        ? Math.Max(delay, seconds) : delay;

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid Cuddler operation ID.");
        var path = operation.StartsWith("tool_", StringComparison.Ordinal) ? ToolPath : "videos";
        using var client = clients.CreateClient(Id);
        var (job, delay) = await MediaJob.VideoStatusAsync(client, $"{path}/{operation}", Key, 2, ct);
        PollSeconds = PollAfter(job, delay);
        VideoOperationStatusResult result;
        if (job.ValueKind == JsonValueKind.Undefined || String(job, "status") is "queued" or "running") result = new VideoOperationPendingResult();
        else if (String(job, "status") is "failed" or "canceled") result = new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(job, Key, "Cuddler video failed or was canceled.") };
        else if (String(job, "status") == "succeeded" && String(Property(job, "output"), "url") is { } url)
        {
            using var assets = clients.CreateClient(Assets);
            result = await NativeVideoMedia.DownloadAsync(assets, url, "mp4", ct);
        }
        else throw new JsonException("Unexpected Cuddler video status or missing output.");
        result.Response = new() { Timestamp = DateTime.UtcNow };
        if (job.ValueKind == JsonValueKind.Object) result.ProviderMetadata = ReportedProviderCost.Attach(Metadata(Id, Details(job)),
            result is VideoOperationCompletedResult ? Cost(job) : null);
        return result;
    }
}
