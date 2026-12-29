using System.Net.Http.Json;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class HopscotchLabsProvider : IVideoProvider
{
    private sealed record Job(string Id, string? Variant);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model", "prompt" });
        NativeMediaOptions.Set(fields, "model", request.Model);
        if (!string.IsNullOrEmpty(request.Prompt)) NativeMediaOptions.Set(fields, "prompt", request.Prompt);
        if (request.Resolution is { } size) NativeMediaOptions.Set(fields, "size", size);
        if (request.Duration is { } seconds) NativeMediaOptions.Set(fields, "seconds", seconds);
        if (request.GenerateAudio is { } audio) NativeMediaOptions.Set(fields, "generate_audio", audio);
        if (request.N is not (null or 1) || request.Seed.HasValue || request.Fps.HasValue || request.AspectRatio is not null)
            throw new ProviderRequestException("Hopscotch accepts one video with size and seconds, not aspect ratio, seed or FPS.", 422);
        if (!fields.TryGetValue("size", out var resolution) || resolution.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(resolution.GetString()))
            throw new ProviderRequestException("Hopscotch video requires a size.");
        var variant = fields.Remove("variant", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var uploads = new Dictionary<string, string>();
        if (request.Image is { } image) Reference("input_reference", image);
        foreach (var reference in request.InputReferences ?? []) Reference("input_reference", reference);
        foreach (var frame in request.FrameImages ?? []) Reference(frame.FrameType switch
        {
            "first_frame" => "input_reference", "last_frame" => "last_frame",
            _ => throw new ProviderRequestException("Expected a first or last video frame.")
        }, frame.Image);
        foreach (var name in new[] { "input_reference", "last_frame" })
            if (fields.TryGetValue(name, out var item) && item.ValueKind == JsonValueKind.String && item.GetString()!.StartsWith("data:", StringComparison.Ordinal))
            { uploads.Add(name, item.GetString()!); fields.Remove(name); }

        using var form = new MultipartFormDataContent();
        if (uploads.Count > 0)
        {
            AddFields(form, ToObject(fields));
            foreach (var (name, data) in uploads) AddDataImage(form, name, data);
            if (form.Headers.ContentLength > UploadLimit) throw new ProviderRequestException("Video upload exceeds 8 MiB.", 413);
        }
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "videos", uploads.Count == 0 ? JsonContent.Create(fields, options: Json) : form,
            "Bearer", ApiKey(), headers, ct, ErrorCode);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), ApiKey());
        var job = new Job(ValidId(String(raw, "id")), variant);
        return new() { Operation = JsonSerializer.Serialize(job, Json), ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = AudioHeaders(response) } };

        void Reference(string name, VideoFile file)
        {
            if (fields.ContainsKey(name)) throw new ProviderRequestException($"Duplicate video reference: {name}.");
            NativeMediaOptions.Set(fields, name, file is VideoFileUrl url ? url.Url : $"data:{file.MediaType};base64,{file.Data}");
        }
    }

    private static string ValidId(string? id) => !string.IsNullOrWhiteSpace(id) && id is not ("." or "..") && !id.Any(char.IsControl)
        ? id : throw new JsonException("Missing or invalid Hopscotch video job ID.");

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<Job>(operation, Json) ?? throw new JsonException("Invalid video operation.");
        var path = "videos/" + Uri.EscapeDataString(ValidId(job.Id));
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", ApiKey(), headers, ct, ErrorCode);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), ApiKey());
        if (String(raw, "id") != job.Id) throw new JsonException("Mismatched video operation.");
        VideoOperationStatusResult result = String(raw, "status") switch
        {
            "queued" or "in_progress" => new VideoOperationPendingResult(),
            "failed" or "cancelled" => new VideoOperationErrorResult { Error = String(Property(raw, "error"), "message") ?? String(raw, "status")! },
            "completed" or "succeeded" => await DownloadAsync(),
            _ => throw new JsonException("Unexpected video job status.")
        };
        result.ProviderMetadata = NativeMediaOptions.Metadata(Id, raw);
        result.Response = new() { ModelId = String(raw, "model")!, Timestamp = DateTime.UtcNow, Headers = AudioHeaders(response) };
        return result;

        async Task<VideoOperationCompletedResult> DownloadAsync()
        {
            var query = job.Variant is null ? "" : "?variant=" + Uri.EscapeDataString(job.Variant);
            using var download = await SendAsync(client, HttpMethod.Get, path + "/content" + query, null, "Bearer", ApiKey(), headers, ct, ErrorCode);
            await using var stream = await download.Content.ReadAsStreamAsync(ct);
            var data = await BoundedBase64Async(stream, 64 * 1024 * 1024, ct);
            if (data.Length == 0) throw new IOException("Empty video download.");
            return new() { Videos = [new() { Type = "base64", Data = data,
                MediaType = download.Content.Headers.ContentType?.MediaType ?? (job.Variant == "last_frame" ? "image/jpeg" : "video/mp4") }] };
        }
    }
}
