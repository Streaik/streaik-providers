using System.Globalization;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class LinkeAIProvider : IImageModelRoutingProvider, IVideoProvider, ISpeechProvider
{
    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => (await ResolveAsync(model, ct)).Type == "image";

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request, null, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(null, request, ct);

    private static void Option(Dictionary<string, JsonElement> options, string name, object? value)
    {
        if (value != null) NativeVideoMedia.Default(options, name, value);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(OpenAIImageGenerationRequest? generate, OpenAIImageEditRequest? edit, CancellationToken ct)
    {
        var entry = await ResolveAsync(generate?.Model ?? edit!.Model, ct);
        if (entry.Type != "image") throw Unsupported();
        if (generate?.ResponseFormat is not (null or "url" or "b64_json")) throw new ProviderRequestException("Invalid image response format.");
        var options = MediaJob.ImageOptions(Id, generate, edit);
        options.Remove("prompt");
        Option(options, "n", generate?.N ?? edit?.N);
        Option(options, "size", generate?.Size ?? edit?.Size);
        Option(options, "quality", generate?.Quality ?? edit?.Quality);
        Option(options, "output_format", generate?.OutputFormat ?? edit?.OutputFormat);
        Option(options, "style", generate?.Style);
        List<string> uploads = [];
        if (edit != null)
        {
            if (edit.Mask != null || edit.MaskFile != null || edit.Markup != null)
                throw new ProviderRequestException("Use named LinkeAI upload parameters for masks or markup.", 422);
            if (edit.ImageFiles is { } files && (files.Any(f => f.Length > FileLimit) || files.Sum(f => f.Length) > FileLimit * 3))
                throw new ProviderRequestException("LinkeAI image upload limit exceeded.", 413);
            foreach (var file in edit.ImageFiles ?? [])
                uploads.Add(await MediaJob.InlineAsync(file, ct));
            foreach (var image in edit.Images ?? []) uploads.Add(image.ImageUrl ?? throw new ProviderRequestException("Missing image URL."));
        }
        var ids = await SubmitAsync(entry, generate?.Prompt ?? edit!.Prompt, options, uploads, ct);
        var output = await PollAsync(ids, entry.Native, ct);
        OpenAIImagesResponse result;
        if (generate?.ResponseFormat == "url")
        {
            result = ImageProviderUsage.Capture(new() { Created = time.GetUtcNow().ToUnixTimeSeconds(),
#pragma warning disable CS0618 // The OpenAI client explicitly requested URL delivery instead of inline bytes.
                Data = output.Files.Select(url => new OpenAIImageData { Url = url }).ToList(),
#pragma warning restore CS0618
                AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(Id, output.Details)) } },
                output.Details, new(), output.Usage);
        }
        else
        {
            using var assets = CreateClient(Assets);
            result = await MediaJob.ImagesAsync(assets, Id, output.Files, output.Details, output.Usage, null, ct);
        }
        if (output.Usage.ValueKind == JsonValueKind.Object) result.Usage = output.Usage.Deserialize<OpenAIImageUsage>(Json);
        return result;
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var entry = await ResolveAsync(request.Model, ct);
        if (entry.Type != "video") throw Unsupported();
        var options = MediaJob.VideoOptions(Id, request, "generate_audio");
        options.Remove("prompt");
        Option(options, "fps", request.Fps);
        var uploads = MediaJob.References(request).Select(x => NativeVideoMedia.Input(x.File, x.Family, x.Family != "video")).ToArray();
        var ids = await SubmitAsync(entry, request.Prompt, options, uploads, ct);
        return new() { Operation = string.Join(',', ids), ProviderMetadata = Metadata(Id, new { task_ids = ids,
            channel_constraints = Property(entry.Native, "channel_constraints") is { ValueKind: JsonValueKind.Array } constraints ? (JsonElement?)constraints : null }),
            Response = new() { ModelId = request.Model, Timestamp = time.GetUtcNow().UtcDateTime } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var parts = operation.Split(',', 101);
        if (parts.Length > 100) throw new ProviderRequestException("Invalid LinkeAI operation.");
        var ids = parts.Select(p => long.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : throw new ProviderRequestException("Invalid LinkeAI task ID.")).Distinct().ToArray();
        var output = await PollAsync(ids, default, ct);
        using var assets = CreateClient(Assets);
        List<VideoOperationVideoData> videos = [];
        var remaining = NativeVideoMedia.InlineLimit;
        foreach (var file in output.Files)
        {
            var (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, file, "video/mp4", remaining, ct);
            remaining -= bytes.Count;
            videos.Add(new() { Type = "base64", Data = Convert.ToBase64String(bytes.AsSpan()), MediaType = mime });
        }
        var task = Property(output.Details, "tasks")[0];
        return new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = Metadata(Id, output.Details),
            Response = new() { ModelId = String(task, "submitted_model") ?? String(task, "model")!, Timestamp = time.GetUtcNow().UtcDateTime } };
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var entry = await ResolveAsync(request.Model, ct);
        if (entry.Type != "speech") throw Unsupported();
        var options = Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "input", "prompt", "stream", "stream_format", "voice" }, true);
        Option(options, "voice_id", request.Voice);
        Option(options, "speed", request.Speed);
        Option(options, "instructions", request.Instructions);
        Option(options, "response_format", request.ResponseFormat);
        var ids = await SubmitAsync(entry, request.Input, options, [], ct);
        var output = await PollAsync(ids, entry.Native, ct);
        using var assets = CreateClient(Assets);
        var remaining = NativeVideoMedia.InlineLimit;
        ByteArrayContent? audio = null;
        List<object> additional = [];
        foreach (var file in output.Files)
        {
            var (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, file, "audio/mpeg", remaining, ct);
            remaining -= bytes.Count;
            if (audio == null)
            {
                audio = new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count);
                audio.Headers.ContentType = new(mime);
            }
            else additional.Add(new { mediaType = mime, data = Convert.ToBase64String(bytes.AsSpan()) });
        }
        var details = ToObject(output.Details);
        if (additional.Count != 0) details["additionalAudio"] = JsonSerializer.SerializeToNode(additional);
        return new SpeechProviderResponse(audio!, Metadata(Id, details)) { ResponseBody = output.Details,
            Usage = output.Usage.ValueKind == JsonValueKind.Object ? output.Usage : null };
    }
}
