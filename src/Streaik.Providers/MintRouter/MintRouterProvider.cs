using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class MintRouterRegistration
{
    public static IServiceCollection AddMintRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MintRouterProvider.Id, "https://api.mintrouter.ai/v1/");
        PublicMediaDelivery.AddClient(services, MintRouterProvider.Assets);
        return services.AddProvider<MintRouterProvider>(MintRouterProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class MintRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true), IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "mintrouter";
    internal const string Assets = Id + "-assets";
    private readonly ZenImageEndpoints _images = new(clients, credentials, Id);
    protected override bool AcceptChatOptionEnvelopes => true;

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _images.GenerateAsync(request, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _images.EditAsync(request, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), edit: true, ct);

    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "request_id", "operation" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("MintRouter video generation requires a prompt.");
        var fields = ToObject(ReadScoped(Id, request.ProviderOptions, VideoControls));
        fields["model"] = request.Model;
        fields["prompt"] = request.Prompt;
        if (request.Duration is { } duration) fields["seconds"] = duration.ToString(CultureInfo.InvariantCulture);
        else fields.TryAdd("seconds", null);
        using var client = CreateClient();
        var key = ApiKey();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "videos", fields, Bearer(key), headers, Json, ct);
        var operation = String(body, "request_id");
        if (!NativeVideoMedia.ValidId(operation)) throw new JsonException("MintRouter returned no valid video request_id.");
        return new()
        {
            Operation = operation!, ProviderMetadata = Metadata(Id, SafeResult(body, key)),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid MintRouter video request ID.");
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, $"videos/{Uri.EscapeDataString(operation)}", null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var metadata = Metadata(Id, SafeResult(body, key));
        var info = new HeaderResponseData { ModelId = String(body, "model") ?? Id, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var status = String(body, "status")?.ToLowerInvariant();
        if (status is "failed" or "error" or "canceled" or "cancelled")
            return new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(body, key, $"MintRouter video ended with status '{status}'."),
                Response = info, ProviderMetadata = metadata };
        if (status is not ("completed" or "succeeded"))
            return new VideoOperationPendingResult { Response = info, ProviderMetadata = metadata };
        if (String(body, "video_url") is not { Length: > 0 } url)
            return new VideoOperationErrorResult { Error = "MintRouter completed the video without a video_url.", Response = info, ProviderMetadata = metadata };

        using var delivery = CreateClient(Assets);
        var result = await NativeVideoMedia.DownloadAsync(delivery, url, String(body, "format"), ct);
        return new VideoOperationCompletedResult { Videos = result.Videos, Response = info, ProviderMetadata = metadata };
    }
}
