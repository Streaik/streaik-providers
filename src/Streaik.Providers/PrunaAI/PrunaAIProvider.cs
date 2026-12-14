using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Catalog;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.PrunaAI;

public static class PrunaAIRegistration
{
    public static IServiceCollection AddPrunaAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PrunaAIProvider.Id, "https://api.pruna.ai/v1/");
        PublicMediaDelivery.AddClient(services, PrunaAIProvider.Assets);
        return services.AddProvider<PrunaAIProvider>(PrunaAIProvider.Id);
    }
}

internal sealed class PrunaAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "prunaai", Assets = "prunaai-assets";
    private const int ImageLimit = 32 * 1024 * 1024, VideoLimit = 64 * 1024 * 1024;
    private static readonly Lazy<Dictionary<string, string?>> ModelTypes = new(() =>
        ProviderCatalog.ReadModels(Id)!.Deserialize<ModelResponse>(Json)!.Data.ToDictionary(model => model.Id[(Id.Length + 1)..], model => (string?)model.Type, StringComparer.OrdinalIgnoreCase));
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "prompt", "stream", "try-sync", "try_sync", "n", "size", "partial_images", "response_format", "mask" };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    internal static bool IsVideoModel(string model) => ModelTypes.Value.GetValueOrDefault(model) == "video";

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(ModelTypes.Value.GetValueOrDefault(model) == "image");

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, ImageOptions(request), null, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, ImageOptions(request), request, ct);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return CompletedImage(await GenerateImageAsync(request, headers, ct), edit: false);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return CompletedImage(await EditImageAsync(request, headers, ct), edit: true);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, int? count,
        Dictionary<string, JsonElement>? options, OpenAIImageEditRequest? edit, CancellationToken ct)
    {
        if (IsVideoModel(model))
            throw new ProviderRequestException("Use the video endpoint for PrunaAI video models.", 422);
        var input = PredictionInput(prompt, options);
        var key = RequiredKey(credentials, Id);
        if (edit is not null)
        {
            var images = new List<string>();
            foreach (var image in edit.Images ?? []) images.Add(await UploadReferenceAsync(image.ImageUrl, key, ct));
            foreach (var file in edit.ImageFiles ?? []) images.Add(await UploadReferenceAsync(await CompatibleImageGeneration.DataImageAsync(file, ct), key, ct));
            if (edit.Mask is { } mask) images.Add(await UploadReferenceAsync(mask.ImageUrl, key, ct));
            if (edit.MaskFile is { } maskFile) images.Add(await UploadReferenceAsync(await CompatibleImageGeneration.DataImageAsync(maskFile, ct), key, ct));
            if (images.Count == 0) throw new ProviderRequestException("PrunaAI image editing requires image references.", 422);
            Set(input, "images", images);
        }

        var result = await StartAsync(model, input, true, key, ct);
        if (Failed(result.Body)) throw new IOException(Error(result.Body, key));
        var url = OutputUrl(result.Body);
        if (string.IsNullOrEmpty(url))
        {
            var id = JobId(String(result.Body, "id"));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                while (Status(result.Body) != "succeeded")
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);
                    result = await PollAsync(id, key, timeout.Token);
                    if (Failed(result.Body)) throw new IOException(Error(result.Body, key));
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("PrunaAI image prediction timed out."); }
            url = OutputUrl(result.Body) ?? throw new JsonException("PrunaAI completed without an image URL.");
        }

        using var assets = clients.CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, FallbackMime(url, "image/jpeg"), ImageLimit, ct);
        var warnings = new List<object>();
        if (!string.IsNullOrWhiteSpace(size) && size != "auto") warnings.Add(Unsupported("size"));
        if (count is > 1) warnings.Add(Unsupported("n"));
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = mime[6..], Data = [new() { B64Json = data }],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(ResultMetadata(result.Body, key), Json),
                ["warnings"] = JsonSerializer.SerializeToElement(warnings, Json) } };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (ModelTypes.Value.GetValueOrDefault(request.Model) == "image")
            throw new ProviderRequestException("Use an image endpoint for PrunaAI image models.", 422);
        var input = PredictionInput(request.Prompt, request.ProviderOptions);
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) Set(input, "aspect_ratio", request.AspectRatio);
        var warnings = new List<object>();
        if (request.N is > 1) warnings.Add(Unsupported("n"));
        if (request.Image is not null || request.InputReferences?.Any() == true)
            warnings.Add(new { type = "other", message = "Pass PrunaAI video references as model-specific provider options." });
        var key = RequiredKey(credentials, Id);
        var result = await StartAsync(request.Model, input, false, key, ct);
        if (Failed(result.Body)) throw new IOException(Error(result.Body, key));
        var job = new VideoJob(JobId(String(result.Body, "id")), request.Model);
        return new() { Operation = JsonSerializer.Serialize(job, Json), Warnings = warnings,
            ProviderMetadata = ResultMetadata(result.Body, key), Response = VideoResponse(result, request.Model) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        VideoJob job;
        try { job = JsonSerializer.Deserialize<VideoJob>(operation, Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new ProviderRequestException("Invalid PrunaAI video operation."); }
        var key = RequiredKey(credentials, Id);
        var result = await PollAsync(JobId(job.Id), key, ct);
        var metadata = ResultMetadata(result.Body, key);
        var response = VideoResponse(result, job.Model);
        if (Failed(result.Body)) return new VideoOperationErrorResult { Error = Error(result.Body, key), ProviderMetadata = metadata, Response = response };
        if (Status(result.Body) != "succeeded") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (OutputUrl(result.Body) is not { Length: > 0 } url)
            return new VideoOperationErrorResult { Error = "PrunaAI completed without a video URL.", ProviderMetadata = metadata, Response = response };
        using var assets = clients.CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, FallbackMime(url, "video/mp4"), VideoLimit, ct);
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", MediaType = mime, Data = data }],
            ProviderMetadata = metadata, Response = response };
    }

    private static Dictionary<string, JsonElement> PredictionInput(string? prompt, IReadOnlyDictionary<string, JsonElement>? options)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("PrunaAI requires a prompt.");
        var input = NativeMediaOptions.Read(Id, options, Controls);
        if (input.Remove("aspectRatio", out var ratio)) input.TryAdd("aspect_ratio", ratio);
        Set(input, "prompt", prompt);
        return input;
    }

    // Keep typed image settings as native fields too, not only the JSON extensions.
    private static Dictionary<string, JsonElement> ImageOptions<T>(T request)
        => JsonSerializer.SerializeToElement(request, Json).EnumerateObject()
            .ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);

    private async Task<Prediction> StartAsync(string model, Dictionary<string, JsonElement> input, bool sync, string key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Length > 256 || model.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.' or '/' or ':')))
            throw new ProviderRequestException("Invalid PrunaAI model ID.");
        using var request = new HttpRequestMessage(HttpMethod.Post, "predictions")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { input }, Json), Encoding.UTF8, "application/json")
        };
        // The API rejects application/json with a charset parameter.
        request.Content.Headers.ContentType!.CharSet = null;
        request.Headers.Add("Model", model);
        if (sync) request.Headers.Add("Try-Sync", "true");
        return await SendAsync(request, key, ct);
    }

    private async Task<Prediction> PollAsync(string id, string key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "predictions/status/" + id);
        return await SendAsync(request, key, ct);
    }

    private async Task<string> UploadReferenceAsync(string? value, string key, CancellationToken ct)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && url.UserInfo.Length == 0) return value!;
        if (value is null || !value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("PrunaAI requires HTTP(S) image URLs or inline images, not file IDs.", 422);
        if (value.Length > ImageLimit * 4L / 3 + 256) throw new ProviderRequestException("PrunaAI reference image is too large.", 413);
        var attachment = EmbeddedAttachment.FromDataUrl(value, null);
        using var request = new HttpRequestMessage(HttpMethod.Post, "files") { Content = attachment.Multipart(fieldName: "content") };
        var result = await SendAsync(request, key, ct);
        return String(Property(result.Body, "urls"), "get") is { Length: > 0 } location ? location
            : throw new JsonException("PrunaAI did not return a reference URL.");
    }

    private async Task<Prediction> SendAsync(HttpRequestMessage request, string key, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        request.Headers.Add("apikey", key);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (body.ValueKind != JsonValueKind.Object) throw new JsonException("PrunaAI must return a JSON object.");
        return new(body, NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private static string JobId(string? id) => id is { Length: > 0 and <= 256 } && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
        ? id : throw new ProviderRequestException("Invalid PrunaAI prediction ID.");
    private static string? Status(JsonElement body) => String(body, "status")?.ToLowerInvariant();
    private static bool Failed(JsonElement body) => Status(body) is "failed" or "error" or "canceled" or "cancelled";
    private static string? OutputUrl(JsonElement body) => String(body, "generation_url") ?? String(body, "output_url");
    private static string Error(JsonElement body, string key) => ProviderErrorText.Sanitize(String(body, "error")
        ?? String(Property(body, "error"), "message") ?? String(body, "message"), [key]) ?? "PrunaAI prediction failed.";
    private static Dictionary<string, JsonElement> ResultMetadata(JsonElement body, string key) => Metadata(Id,
        SafeMediaResult(body, key, new[] { String(body, "generation_url"), String(body, "output_url") }.OfType<string>()));
    private static HeaderResponseData VideoResponse(Prediction result, string model) => new() { Timestamp = DateTime.UtcNow, ModelId = model, Headers = result.Headers };
    private static object Unsupported(string feature) => new { type = "unsupported", feature };
    private static string FallbackMime(string url, string fallback)
        => (fallback, Path.GetExtension(PublicMediaDelivery.RequirePublicHttpsUri(url).AbsolutePath).ToLowerInvariant()) switch
        {
            ("image/jpeg", ".png") => "image/png", ("image/jpeg", ".webp") => "image/webp",
            ("video/mp4", ".webm") => "video/webm", ("video/mp4", ".mov") => "video/quicktime", _ => fallback
        };
    private sealed record Prediction(JsonElement Body, Dictionary<string, string> Headers);
    private sealed record VideoJob(string Id, string Model);
}
