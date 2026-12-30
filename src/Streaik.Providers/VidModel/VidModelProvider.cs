using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VidModelRegistration
{
    public static IServiceCollection AddVidModel(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VidModelProvider.Id, "https://api.vidmodel.ai/openapi/v1/");
        PublicMediaDelivery.AddClient(services, VidModelProvider.Delivery);
        return services.AddProvider<VidModelProvider>(VidModelProvider.Id);
    }
}

internal sealed partial class VidModelProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? clock = null)
    : IModelListingProvider, IImageModelRoutingProvider, IVideoProvider
{
    internal const string Id = "vidmodel";
    internal const string Delivery = "vidmodel-delivery";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct))
            if (IsVideoModel(model.Id) || IsImageModel(model.Id)) yield return model;
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));

    private sealed record Job(string TaskId, string Status, JsonElement Body, Dictionary<string, string> Headers)
    {
        internal string Failure => $"VidModel task {TaskId} {Status}: {String(Body, "errorCode")} {String(Body, "errorMsg")}".TrimEnd();
        internal HeaderResponseData Response(string model) => new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = Headers };
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 20 } && id.All(char.IsAsciiDigit);

    private async Task<Job> TaskAsync(string path, object? body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);
        request.Headers.Authorization = new("Bearer", key);
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct,
            errorText: error => String(error, "errorMsg"), errorCode: error => String(error, "errorCode"));
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var taskId = String(result, "taskId");
        var status = String(result, "taskStatus");
        if (!ValidId(taskId) || body == null && path != $"tasks/{taskId}" || status == null)
            throw new JsonException("Invalid VidModel task response.");
        if (status is not ("SUCCEEDED" or "PENDING" or "RUNNING" or "FAILED" or "UNKNOWN"))
            throw new JsonException($"Invalid VidModel task status for {taskId}.");
        if (status is "FAILED" or "UNKNOWN") result = NativeMediaOptions.SafeResult(result, key);
        var job = new Job(taskId!, status, result, NativeHttp.SafeResponseMetadataHeaders(response));
        if (body != null && status != "PENDING") throw new ProviderRequestException(job.Failure, 502);
        return job;
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = await TaskAsync("aigc/video-generation/tasks", VideoBody(request), headers, ct);
        return new() { Operation = $"{request.Model}/{job.TaskId}", Response = job.Response(request.Model),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(job.Body, RequiredKey(credentials, Id))) };
    }

    // One status request per protected operation lookup. The Gateway owns the chat polling deadline.
    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (operation.Split('/') is not [var model, var taskId] || !IsVideoModel(model) || !ValidId(taskId))
            throw new ProviderRequestException("Invalid VidModel operation.");
        var job = await TaskAsync($"tasks/{taskId}", null, headers, ct);
        var url = String(job.Body, "videoUrl");
        var metadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(job.Body, RequiredKey(credentials, Id), url));
        var response = job.Response(model);
        if (job.Status is "PENDING" or "RUNNING") return new VideoOperationPendingResult { Response = response, ProviderMetadata = metadata };
        if (job.Status != "SUCCEEDED" || string.IsNullOrWhiteSpace(url))
            return new VideoOperationErrorResult { Error = job.Status == "SUCCEEDED" ? $"Missing videoUrl for task {taskId}." : job.Failure,
                Response = response, ProviderMetadata = metadata };
        using var delivery = clients.CreateClient(Delivery);
        var video = await PublicMediaDelivery.DownloadAsync(delivery, url, "video/mp4", 100 * 1024 * 1024, ct);
        if (video.Data.Length == 0) throw new JsonException("Empty VidModel video.");
        return new VideoOperationCompletedResult { Response = response, ProviderMetadata = metadata,
            Videos = [new VideoOperationVideoData { Type = "base64", MediaType = video.Mime, Data = video.Data }] };
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Stream == true || request.ResponseFormat is not (null or "url" or "b64_json"))
            throw new ProviderRequestException("VidModel supports non-streaming image URLs or base64 results.");
        return ImagesAsync(ImageBody(request.Model, request.Prompt, request.Size, request.N, [], request.AdditionalProperties),
            request.ResponseFormat == "url", headers, ct);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Stream == true || request.ImageFiles?.Length > 0 || request.MaskFile != null || request.Mask != null || request.Markup != null)
            throw new ProviderRequestException("VidModel requires public image URLs and does not support masks, markup or streaming.");
        return ImagesAsync(ImageBody(request.Model, request.Prompt, request.Size, request.N,
            (request.Images ?? []).Select(image => image.ImageUrl), request.AdditionalProperties),
            request.AdditionalProperties?.GetValueOrDefault("response_format").ToString() == "url", headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(object body, bool returnUrls, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        try
        {
            var created = await TaskAsync("aigc/image-generation/tasks", body, headers, token);
            for (var attempt = 0; attempt < 150; attempt++)
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(2), clock ?? TimeProvider.System, token);
                var job = await TaskAsync($"tasks/{created.TaskId}", null, headers, token);
                if (job.Status is "PENDING" or "RUNNING") continue;
                if (job.Status != "SUCCEEDED") throw new ProviderRequestException(job.Failure, 502);
                return await DeliverImagesAsync(job, returnUrls, token);
            }
            throw new ProviderRequestException($"VidModel task {created.TaskId} exceeded the polling limit.", 504);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("VidModel image generation timed out.", 504);
        }
    }

    private async Task<OpenAIImagesResponse> DeliverImagesAsync(Job job, bool returnUrls, CancellationToken ct)
    {
        var items = Property(job.Body, "imageUrls");
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is < 1 or > 9
            || items.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())))
            throw new JsonException($"Invalid imageUrls for VidModel task {job.TaskId}.");
        var urls = items.EnumerateArray().Select(item => item.GetString()!).ToArray();
        using var delivery = clients.CreateClient(Delivery);
        var data = new List<OpenAIImageData>();
        string? format = null;
        foreach (var url in urls)
        {
            if (returnUrls)
            {
                PublicMediaDelivery.RequirePublicHttpsUri(url);
#pragma warning disable CS0618 // Only for explicit OpenAI response_format=url requests.
                data.Add(new() { Url = url });
#pragma warning restore CS0618
                continue;
            }
            var image = await PublicMediaDelivery.DownloadAsync(delivery, url, "image/jpeg", 25 * 1024 * 1024, ct);
            if (image.Data.Length == 0) throw new JsonException("Empty VidModel image.");
            format ??= image.Mime[6..];
            data.Add(new() { B64Json = image.Data });
        }
        var metadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(job.Body, RequiredKey(credentials, Id), urls));
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = format, Data = data,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(metadata, Json) } };
    }
}
