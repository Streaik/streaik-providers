using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ExperientialLabsProvider : IVideoProvider
{
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt" };

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var content = JsonContent.Create(ImagePayload(request), options: Json);
        return await SendImageAsync("images/generations", content, request.OutputFormat, request.ResponseFormat == "url" && request.Stream != true, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImagePayload(request);
        using HttpContent content = request.ImageFiles is { Length: > 0 } || request.MaskFile is not null
            ? ImageForm(request, fields) : JsonContent.Create(fields, options: Json);
        var url = fields.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } format && format.GetString() == "url";
        return await SendImageAsync("images/edits", content, request.OutputFormat, url && request.Stream != true, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);
    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static Dictionary<string, JsonElement> ImagePayload<T>(T request)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        fields.Remove("stream");
        fields.Remove("partial_images");
        return fields;
    }

    private static MultipartFormDataContent ImageForm(OpenAIImageEditRequest request, Dictionary<string, JsonElement> fields)
    {
        var form = new MultipartFormDataContent();
        try
        {
            fields.Remove("images"); fields.Remove("mask");
            AddFields(form, ToObject(fields));
            var field = (request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) > 1 ? "image[]" : "image";
            foreach (var file in request.ImageFiles ?? []) AddFile(form, field, file);
            foreach (var image in request.Images ?? []) AddDataImage(form, field, image.ImageUrl);
            if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
            else if (request.Mask is { } inlineMask) AddDataImage(form, "mask", inlineMask.ImageUrl);
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    private async Task<OpenAIImagesResponse> SendImageAsync(string path, HttpContent content, string? format, bool url,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var result = CompatibleImageGeneration.ReadResult(body, Id, format ?? "png", wrapProviderMetadata: true);
        if (!url)
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return ImageProviderUsage.Capture(result, body, NativeHttp.SafeResponseMetadataHeaders(response), Property(body, "usage"));
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("Video requires a prompt.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        if (request.Duration is { } seconds) NativeMediaOptions.Set(payload, "seconds", seconds.ToString(CultureInfo.InvariantCulture));
        if (request.Resolution is { Length: > 0 } size) NativeMediaOptions.Set(payload, "size", size);
        if ((request.Image ?? request.InputReferences?.FirstOrDefault()) is { } reference)
            NativeMediaOptions.Set(payload, "input_reference", new { image_url = ImageReference(reference) });
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "videos", payload, Bearer(key), headers, Json, ct);
        var id = String(raw, "id");
        if (!ValidVideoId(id)) throw new JsonException("Experiential Labs returned no valid video ID.");
        var body = NativeMediaOptions.SafeResult(raw, key);
        return new()
        {
            Operation = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id!, request.Model), Json)),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
                .Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = DecodeVideo(operation);
        var key = ApiKey();
        var path = $"videos/{Uri.EscapeDataString(job.Id)}";
        using var client = CreateClient();
        using var status = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, ct);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(status, Json, ct), key);
        var metadata = NativeMediaOptions.Metadata(Id, body);
        var response = new HeaderResponseData { ModelId = String(body, "model") ?? job.Model, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(status) };
        switch (String(body, "status"))
        {
            case "queued" or "in_progress":
                return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
            case "failed" or "canceled" or "cancelled":
                return new VideoOperationErrorResult { ProviderMetadata = metadata, Response = response,
                    Error = String(Property(body, "error"), "message") ?? String(body, "error") ?? "Experiential Labs video failed." };
            case "completed": break;
            default: throw new JsonException("Unexpected Experiential Labs video status.");
        }

        using var content = await SendAsync(client, HttpMethod.Get, path + "/content", null, "Bearer", key, headers, ct);
        var mime = content.Content.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream") mime = "video/mp4";
        if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Experiential Labs returned non-video content.");
        if (content.Content.Headers.ContentLength > VideoLimit) throw new ProviderRequestException("Video exceeds the gateway's inline size limit.", 413);
        await using var stream = await content.Content.ReadAsStreamAsync(ct);
        return new VideoOperationCompletedResult
        {
            Videos = [new() { Type = "base64", Data = await BoundedBase64Async(stream, VideoLimit, ct), MediaType = mime }],
            ProviderMetadata = ReportedProviderCost.Attach(metadata, ResponseCost(body)), Response = response
        };
    }

    private static string ImageReference(VideoFile file) => file switch
    {
        VideoFileUrl url => PublicMediaDelivery.RequirePublicHttpsUri(url.Url).AbsoluteUri,
        { Data: { } data } when data.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) => data,
        { Data: { Length: > 0 } data, MediaType: { } type } when type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) => $"data:{type};base64,{data}",
        _ => throw new ProviderRequestException("Video input_reference must be an image.", 422)
    };

    private static VideoJob DecodeVideo(string operation)
    {
        if (operation.Length <= 4096)
        {
            try
            {
                var job = JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(operation), Json);
                if (job is not null && ValidVideoId(job.Id) && !string.IsNullOrWhiteSpace(job.Model)) return job;
            }
            catch (Exception error) when (error is JsonException or FormatException) { }
        }
        throw new ProviderRequestException("Invalid Experiential Labs video operation.");
    }

    private static bool ValidVideoId(string? id) => id is { Length: > 0 and <= 256 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private sealed record VideoJob(string Id, string Model);
}
