using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ModelScope;

internal sealed partial class ModelScopeProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "image_url", "size", "stream", "partial_images", "response_format", "n", "mask", "images"
    };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, null, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, request, headers, ct);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var part in CompletedImages(await GenerateImageAsync(request, headers, ct), edit: false))
        {
            ct.ThrowIfCancellationRequested();
            yield return part;
        }
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var part in CompletedImages(await EditImageAsync(request, headers, ct), edit: true))
        {
            ct.ThrowIfCancellationRequested();
            yield return part;
        }
    }

    private static IEnumerable<JsonElement> CompletedImages(OpenAIImagesResponse result, bool edit)
        => (result.Data ?? []).Select((image, index) => NativeMediaOptions.CompletedImage(new OpenAIImagesResponse
        {
            Created = result.Created, Data = [image], Size = result.Size, OutputFormat = result.OutputFormat,
            AdditionalProperties = result.AdditionalProperties, Usage = index == 0 ? result.Usage : null
        }, edit));

    private async Task<OpenAIImagesResponse> GenerateAsync(string model, string prompt, string? size, int? count,
        IReadOnlyDictionary<string, JsonElement>? extensions, OpenAIImageEditRequest? edit, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(prompt))
            throw new ProviderRequestException("ModelScope images require a model and a prompt.");
        var payload = NativeMediaOptions.Read(Id, extensions, Reserved);
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "prompt", prompt);
        if (size is not null) NativeMediaOptions.Set(payload, "size", size);
        var warnings = new List<object>();
        if (count > 1) Warn("n", "ModelScope returns one image per task.");
        if (edit is not null)
        {
            if ((edit.ImageFiles?.Length ?? 0) + (edit.Images?.Length ?? 0) > 1) Warn("files", "Only the first input image is used.");
            if (edit.Mask is not null || edit.MaskFile is not null) Warn("mask", "ModelScope does not support masks.");
            NativeMediaOptions.Set(payload, "image_url", await EditImageUrlAsync(edit, ct));
        }

        var key = ApiKey();
        using var client = CreateClient();
        var submission = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "images/generations", payload, outbound =>
        {
            Bearer(key)(outbound);
            outbound.TryAddWithoutValidation("X-ModelScope-Async-Mode", "true");
        }, headers, Json, ct);
        var taskId = String(submission, "task_id");
        if (string.IsNullOrWhiteSpace(taskId) || taskId is "." or "..")
            throw new JsonException("ModelScope returned no valid image task ID.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            var task = await PollAsync(client, key, taskId, deadline.Token);
            using var assets = CreateClient(Assets);
            var output = new List<OpenAIImageData>();
            string? outputFormat = null;
            var remaining = ImageLimit;
            var assetUrls = new List<string>();
            foreach (var image in Array(Property(task, "output_images")))
            {
                if (image.ValueKind != JsonValueKind.String || image.GetString() is not { Length: > 0 } url) continue;
                var asset = url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                    ? InlineImage(url, remaining)
                    : await PublicMediaDelivery.DownloadAsync(assets, url, "image/png", remaining, deadline.Token);
                if (asset.Data.Length == 0 || !asset.Mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("ModelScope returned an invalid image asset.");
                remaining -= asset.Data.Length / 4 * 3 - (asset.Data.EndsWith("==", StringComparison.Ordinal) ? 2 : asset.Data.EndsWith('=') ? 1 : 0);
                outputFormat ??= asset.Mime[6..];
                output.Add(new() { B64Json = asset.Data });
                if (!url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) assetUrls.Add(url);
            }
            if (output.Count == 0) throw new JsonException("ModelScope returned no output images.");

            // Keep task metadata, without duplicating inline image bytes or exposing signed asset URLs.
            var rawTask = Copy(task)!.AsObject();
            rawTask.Remove("output_images");
            var metadata = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(rawTask, Json), key);
            foreach (var url in assetUrls) metadata = NativeMediaOptions.SafeResult(metadata, key, url);
            var result = new OpenAIImagesResponse { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = output,
                OutputFormat = outputFormat, Size = size, AdditionalProperties = new()
                {
                    ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, new
                    { submission = NativeMediaOptions.SafeResult(submission, key), task = metadata }), Json)
                } };
            if (warnings.Count > 0) result.AdditionalProperties["warnings"] = JsonSerializer.SerializeToElement(warnings, Json);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("ModelScope image task timed out.", 504);
        }

        void Warn(string feature, string details) => warnings.Add(new { type = "unsupported", feature, details });
    }

    private static async Task<JsonElement> PollAsync(HttpClient client, string key, string taskId, CancellationToken ct)
    {
        var delay = 2000;
        while (true)
        {
            var task = await NativeHttp.GetAsync<JsonElement>(client, $"tasks/{Uri.EscapeDataString(taskId)}", outbound =>
            {
                Bearer(key)(outbound);
                outbound.TryAddWithoutValidation("X-ModelScope-Task-Type", "image_generation");
            }, ct);
            switch (String(task, "task_status")?.ToUpperInvariant())
            {
                case "SUCCEED": return task;
                case "FAILED" or "CANCELED" or "CANCELLED": throw new IOException("ModelScope image task failed.");
                case null or "": throw new JsonException("ModelScope returned no image task status.");
            }
            await Task.Delay(delay, ct);
            delay = Math.Min(delay * 3 / 2, 10000);
        }
    }

    private static async Task<string> EditImageUrlAsync(OpenAIImageEditRequest edit, CancellationToken ct)
    {
        if (edit.ImageFiles?.FirstOrDefault() is { } file)
        {
            if (file.Length is <= 0 or > ImageLimit) throw new ProviderRequestException("ModelScope image upload is empty or too large.", 422);
            using var content = new MemoryStream();
            await file.CopyToAsync(content, ct);
            var mime = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(file.ContentType, out var parsed)
                && parsed.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true ? parsed.MediaType : "image/png";
            return $"data:{mime};base64,{Convert.ToBase64String(content.ToArray())}";
        }
        var url = edit.Images?.FirstOrDefault()?.ImageUrl;
        if (url?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) == true)
        {
            _ = InlineImage(url, ImageLimit);
            return url;
        }
        try { return PublicMediaDelivery.RequirePublicHttpsUri(url).AbsoluteUri; }
        catch (IOException) { throw new ProviderRequestException("ModelScope image editing requires an image upload, data URL, or public HTTPS URL.", 422); }
    }

    private static (string Data, string Mime) InlineImage(string url, int limit)
    {
        var comma = url.IndexOf(',');
        if (comma <= 18 || !url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
            || (long)url.Length - comma - 1 > ((long)limit + 2) / 3 * 4)
            throw new ProviderRequestException("ModelScope image data URL is invalid or too large.", 422);
        var file = EmbeddedAttachment.FromDataUrl(url, null);
        if (file.Bytes.Length > limit || !file.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("ModelScope image data URL is invalid or too large.", 422);
        return (Convert.ToBase64String(file.Bytes), file.MediaType);
    }
}
