using System.Buffers.Text;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ApertisProvider : IVideoProvider
{
    private const string OperationPrefix = "apv1_";
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "input_reference", "images", "seconds", "duration", "size", "aspect_ratio" };
    private sealed record VideoOperation(string TaskId, string Model, string Route);

    private static bool IsVeo(string model) => model.StartsWith("veo", StringComparison.OrdinalIgnoreCase);
    private static bool UseMultipartVideo(string model) => model.Equals("veo_3_1", StringComparison.OrdinalIgnoreCase)
        || model.Equals("veo_3_1-fast", StringComparison.OrdinalIgnoreCase);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsVeo(request.Model) || string.IsNullOrWhiteSpace(request.Prompt))
            throw new ProviderRequestException("Apertis video requires a Veo model and a prompt.");
        var multipart = UseMultipartVideo(request.Model);
        var options = ToObject(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoControls));
        options["model"] = request.Model;
        options["prompt"] = request.Prompt;
        var images = new[] { request.Image }.OfType<VideoFile>().Concat(request.InputReferences ?? [])
            .Concat((request.FrameImages ?? []).Select(frame => frame.Image).OfType<VideoFile>()).ToArray();
        var warnings = new List<object>();
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.Seed is not null) warnings.Add(new { type = "unsupported", feature = "seed" });
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        using var client = CreateClient();
        var key = ApiKey();
        using var content = multipart ? BuildForm() : BuildJson();
        using var upstream = await SendAsync(client, HttpMethod.Post, multipart ? "v1/videos" : "v1/video/create", content, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var taskId = String(raw, "id");
        if (!ValidTaskId(taskId)) throw new JsonException("Apertis did not return a valid task ID.");
        var operation = new VideoOperation(taskId!, request.Model, multipart ? "videos" : "create");
        return new() { Operation = OperationPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(operation, Json)), Warnings = warnings,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key)), Response = VideoInfo(raw, request.Model, upstream) };

        HttpContent BuildForm()
        {
            if (images.Length == 0) throw new ProviderRequestException("This Apertis video model requires an input reference image.");
            if (images.Length > 1) warnings.Add(new { type = "unsupported", feature = "multiple_reference_images" });
            options["seconds"] = (request.Duration ?? 5).ToString(CultureInfo.InvariantCulture);
            options["size"] = !string.IsNullOrWhiteSpace(request.Resolution) ? request.Resolution.Replace(':', 'x')
                : request.AspectRatio == "9:16" ? "720x1280" : "16x9";
            var form = new MultipartFormDataContent();
            try
            {
                AddFields(form, options);
                AddDataImage(form, "input_reference", ImageData(images[0]));
                return form;
            }
            catch { form.Dispose(); throw; }
        }

        HttpContent BuildJson()
        {
            if (!string.IsNullOrWhiteSpace(request.Resolution)) options["size"] = request.Resolution;
            if (!string.IsNullOrWhiteSpace(request.AspectRatio)) options["aspect_ratio"] = request.AspectRatio;
            if (request.Duration is { } duration) options["duration"] = duration;
            if (images.Length > 0) options["images"] = JsonSerializer.SerializeToNode(images.Select(ImageData), Json);
            return JsonContent.Create(options, options: Json);
        }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = DecodeOperation(operation);
        var task = Uri.EscapeDataString(job.TaskId);
        using var client = CreateClient();
        var key = ApiKey();
        using var upstream = await SendAsync(client, HttpMethod.Get, job.Route == "videos" ? $"v1/videos/{task}" : $"v1/video/query?id={task}",
            null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var url = String(raw, "video_url") ?? String(raw, "url");
        var safe = NativeMediaOptions.SafeResult(raw, key, url);
        var metadata = NativeMediaOptions.Metadata(Id, safe);
        var info = VideoInfo(raw, job.Model, upstream);
        var status = String(raw, "status")?.Trim().ToLowerInvariant();
        if (status is "failed" or "error" or "cancelled" or "canceled")
            return new VideoOperationErrorResult { Error = String(safe, "error") ?? String(safe, "message") ?? "Apertis video generation failed.",
                Response = info, ProviderMetadata = metadata };
        if (status is not ("completed" or "succeeded" or "success"))
            return new VideoOperationPendingResult { Response = info, ProviderMetadata = metadata };
        if (string.IsNullOrWhiteSpace(url))
            return new VideoOperationErrorResult { Error = "Apertis completed the video without a result URL.", Response = info, ProviderMetadata = metadata };
        using var delivery = CreateClient(Delivery);
        var fallback = Uri.TryCreate(url, UriKind.Absolute, out var target) ? Path.GetExtension(target.AbsolutePath).ToLowerInvariant() switch
            { ".webm" => "video/webm", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", ".avi" => "video/x-msvideo", _ => "video/mp4" } : "video/mp4";
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, 25 * 1024 * 1024, ct);
        if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Apertis returned a non-video asset.");
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
            Response = info, ProviderMetadata = metadata, Warnings = [] };
    }

    private static VideoOperation DecodeOperation(string operation)
    {
        if (operation.Length <= 2048 && operation.StartsWith(OperationPrefix, StringComparison.Ordinal))
            try
            {
                var job = JsonSerializer.Deserialize<VideoOperation>(Base64Url.DecodeFromChars(operation.AsSpan(OperationPrefix.Length)), Json);
                if (job is { Model.Length: > 0 } && ValidTaskId(job.TaskId) && IsVeo(job.Model)
                    && job.Route == (UseMultipartVideo(job.Model) ? "videos" : "create")) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        throw new ProviderRequestException("Invalid Apertis video operation.");
    }

    private static bool ValidTaskId(string? value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..") && !value.Any(char.IsControl);

    private static HeaderResponseData VideoInfo(JsonElement raw, string model, HttpResponseMessage upstream)
    {
        var timestamp = Property(raw, "status_update_time");
        var seconds = timestamp.ValueKind == JsonValueKind.Number && timestamp.TryGetInt64(out var time) ? time : ProviderModelJson.ReadCreated(raw);
        return new() { ModelId = model, Timestamp = seconds is >= -62135596800 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value).UtcDateTime : DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
    }

    private static string ImageData(VideoFile image)
    {
        if (image.Type == "file_id" || (image is VideoFileUrl url ? url.Url : image.Data) is not { Length: > 0 } data)
            throw new ProviderRequestException("Apertis requires image bytes or a URL.");
        if (data.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return data;
        if (Uri.TryCreate(data, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0) return data;
        if (image.Type == "url") throw new ProviderRequestException("Apertis requires an HTTPS image URL.");
        var mime = image.MediaType ?? "image/png";
        if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || mime.Contains(';') || mime.Contains(','))
            throw new ProviderRequestException("Apertis requires an image reference.");
        return $"data:{mime};base64,{data}";
    }
}
