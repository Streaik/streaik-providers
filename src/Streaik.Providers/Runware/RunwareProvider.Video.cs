using System.Buffers.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Runware;

internal sealed partial class RunwareProvider
{
    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var body = Inference(ReadScoped(Id, request.ProviderOptions, Controls), "videoInference", id, request.Model);
        Set(body, "deliveryMethod", "async");
        Put(body, "positivePrompt", request.Prompt);
        Put(body, "duration", request.Duration);
        Put(body, "fps", request.Fps);
        Put(body, "numberResults", request.N);
        Put(body, "seed", request.Seed);
        Dimensions(body, request.Resolution);

        var frames = new Dictionary<string, string>(StringComparer.Ordinal);
        var references = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (request.Image is { } image)
        {
            if (image.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true) AddReference(image);
            else frames["first"] = VideoInput(image);
        }
        foreach (var frame in request.FrameImages ?? [])
        {
            var name = frame.FrameType?.ToLowerInvariant() switch
            {
                "first" or "first_frame" => "first", "last" or "last_frame" => "last",
                _ => throw new ProviderRequestException("Runware supports first and last video frames.")
            };
            frames[name] = VideoInput(frame.Image);
        }
        foreach (var reference in request.InputReferences ?? []) AddReference(reference);
        if (frames.Count > 0 && !body.ContainsKey("frameImages"))
            Set(body, "frameImages", frames.Select(frame => new { frame = frame.Key, inputImages = frame.Value }).ToArray());
        foreach (var (name, values) in references) if (!body.ContainsKey(name)) Set(body, name, values);

        var key = ApiKey();
        var result = await SendTasksAsync([body], key, headers, ct);
        if (TaskFailure(result, id, key) is { } error) throw new IOException(error);
        if (Rows(result, "data", id).Length == 0) throw new JsonException("Runware did not acknowledge the video task.");
        var warnings = new List<object>();
        if (request.AspectRatio is not null) warnings.Add(new { type = "unsupported", feature = "aspectRatio" });
        if (request.GenerateAudio is not null) warnings.Add(new { type = "unsupported", feature = "generateAudio" });
        return new() { Operation = JsonSerializer.Serialize(new VideoJob(id, request.Model, TextOption(body, "outputFormat")), Json),
            ProviderMetadata = Metadata(Id, Safe(result, key)), Warnings = warnings,
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = request.Model, Headers = result.Headers } };

        void AddReference(VideoFile file)
        {
            var field = file.MediaType?.Split('/')[0]?.ToLowerInvariant() switch
            {
                "video" => "referenceVideos", "audio" => "inputAudios", "image" or null => "referenceImages",
                _ => throw new ProviderRequestException("Unsupported Runware video reference type.")
            };
            if (!references.TryGetValue(field, out var values)) references[field] = values = [];
            values.Add(VideoInput(file));
        }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        VideoJob job;
        try { job = JsonSerializer.Deserialize<VideoJob>(operation, Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new ProviderRequestException("Invalid Runware video operation."); }
        if (job.Id == Guid.Empty || string.IsNullOrWhiteSpace(job.Model)) throw new ProviderRequestException("Invalid Runware video operation.");
        var key = ApiKey();
        var result = await PollAsync(job.Id, key, headers, ct);
        var metadata = Metadata(Id, Safe(result, key));
        var response = new HeaderResponseData { Timestamp = DateTime.UtcNow, ModelId = job.Model, Headers = result.Headers };
        if (TaskFailure(result, job.Id, key) is { } error)
            return new VideoOperationErrorResult { Error = error, ProviderMetadata = metadata, Response = response };
        var rows = Rows(result, "data", job.Id);
        var outputs = rows.Select(row => Asset(row, "video")).OfType<string>().ToArray();
        if (outputs.Length == 0)
            return rows.Any(row => String(row, "status")?.ToLowerInvariant() is "success" or "completed" or "succeeded")
                ? new VideoOperationErrorResult { Error = "Runware completed the task without a video.", ProviderMetadata = metadata, Response = response }
                : new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        var mime = job.Format?.ToUpperInvariant() switch { "WEBM" => "video/webm", "MOV" => "video/quicktime", _ => "video/mp4" };
        using var assets = CreateClient(Assets);
        var videos = new List<VideoOperationVideoData>();
        var remaining = VideoLimit;
        foreach (var value in outputs)
        {
            var inline = await InlineAsync(assets, value, mime, remaining, ct);
            videos.Add(new() { Type = "base64", Data = inline.Data, MediaType = inline.Mime });
            remaining -= inline.Bytes;
        }
        return new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = metadata, Response = response };
    }

    private static string VideoInput(VideoFile file)
    {
        if (file is VideoFileUrl url) return PublicMediaDelivery.RequirePublicHttpsUri(url.Url).AbsoluteUri;
        var data = file.Data ?? throw new ProviderRequestException("Runware requires an inline video reference or HTTPS URL.");
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && data.IndexOf(',') is > 0 and var comma
            && data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) data = data[(comma + 1)..];
        if (!Base64.IsValid(data, out var length) || length == 0 || length > VideoLimit)
            throw new ProviderRequestException("Runware received invalid or oversized reference data.");
        return data;
    }

    private sealed record VideoJob(Guid Id, string Model, string? Format);
}
