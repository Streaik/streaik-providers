using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers;

public static class SegmindProviderRegistration
{
    public static IServiceCollection AddSegmind(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SegmindProvider.Id, "https://api.segmind.com/");
        PublicMediaDelivery.AddClient(services, SegmindProvider.Assets);
        return services.AddProvider<SegmindProvider>(SegmindProvider.Id);
    }
}

internal sealed class SegmindProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IImageProvider, IVideoProvider
{
    internal const string Id = "segmind";
    internal const string Assets = Id + "-assets";
    private const int ImageLimit = 20 * 1024 * 1024;
    private const string VideoOperationPrefix = "segmind-v2-";
    private static readonly HashSet<string> GatewayFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "n", "size", "response_format", "stream", "partial_images", "files", "images", "mask"
    };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidModel(request.Model))
            throw new ProviderRequestException("Invalid Segmind model ID.");
        var payload = ToObject(request);
        foreach (var name in payload.Select(entry => entry.Key).Where(GatewayFields.Contains).ToArray()) payload.Remove(name);
        if (request.Prompt is not null) payload["prompt"] = request.Prompt;

        var warnings = new List<object>();
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.Size is not null) warnings.Add(new { type = "unsupported", feature = "size",
            details = "Pass the model's native size parameters through provider metadata." });

        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"v1/{Uri.EscapeDataString(request.Model)}")
        {
            Content = JsonContent.Create(payload, options: Json)
        };
        message.Headers.Add("x-api-key", RequiredKey(credentials, Id));
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var format = mediaType switch
        {
            "image/png" => "png", "image/jpeg" => "jpeg", "image/webp" => "webp", "image/gif" => "gif",
            "image/avif" => "avif", "image/bmp" => "bmp", "image/svg+xml" => "svg",
            _ => throw new JsonException("Segmind did not return a supported image content type.")
        };
        await using var image = await response.Content.ReadAsStreamAsync(ct);
        var encoded = await BoundedBase64Async(image, ImageLimit, ct);
        var rawHeaders = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers)) rawHeaders[name] = string.Join(", ", values);
        var safeHeaders = NativeHttp.SafeResponseMetadataHeaders(rawHeaders);
        if (rawHeaders.TryGetValue("x-seed-value", out var seed)) safeHeaders["x-seed-value"] = seed;
        var extensions = new Dictionary<string, JsonElement>
        {
            ["providerMetadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [Id] = new { headers = safeHeaders } })
        };
        if (warnings.Count > 0) extensions["warnings"] = JsonSerializer.SerializeToElement(warnings);
        return new OpenAIImagesResponse { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = format,
            Data = [new() { B64Json = encoded }], AdditionalProperties = extensions };
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Segmind image inputs are model-specific. Pass native inputs through provider metadata on the generation endpoint.", 422);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidModel(request.Model)) throw new ProviderRequestException("Invalid Segmind model ID.");
        if (request.Image is not null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true)
            throw new ProviderRequestException("Segmind video media inputs are model-specific. Pass native media fields through provider metadata.", 422);

        var payload = NativeMediaOptions.Read(Id, request.ProviderOptions, Controls);
        if (!string.IsNullOrWhiteSpace(request.Prompt)) Default(payload, "prompt", request.Prompt);
        if (request.AspectRatio is { Length: > 0 } ratio) Default(payload, "aspect_ratio", ratio);
        if (request.Duration is { } duration) Default(payload, "duration", duration);
        if (request.Resolution is { Length: > 0 } resolution) Default(payload, "resolution", resolution);
        if (request.Seed is { } seed) Default(payload, "seed", seed);
        if (request.Fps is { } fps) Default(payload, "fps", fps);
        if (request.GenerateAudio is { } audio) Default(payload, "generate_audio", audio);

        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"v2/{Uri.EscapeDataString(request.Model)}")
        {
            Content = JsonContent.Create(payload, options: Json)
        };
        var key = RequiredKey(credentials, Id);
        message.Headers.Add("x-api-key", key);
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var requestId = String(body, "request_id");
        if (!ValidId(requestId)) throw new JsonException("Segmind did not return a valid video request ID.");
        return new VideoOperationStartResult
        {
            Operation = Encode(requestId!, request.Model),
            Warnings = request.N is > 1 ? [new { type = "unsupported", feature = "n", details = "Segmind videos run one operation per request." }] : [],
            ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(body, key)),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (requestId, modelId) = Decode(operation);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Get, $"v2/requests/{Uri.EscapeDataString(requestId)}");
        var key = RequiredKey(credentials, Id);
        message.Headers.Add("x-api-key", key);
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        var info = new HeaderResponseData { ModelId = modelId, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };

        JsonElement body;
        if ((int)response.StatusCode == 422)
        {
            body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            return new VideoOperationErrorResult
            {
                Error = ProviderErrorText.Sanitize(String(body, "error"), [key]) ?? "Segmind video generation failed.",
                ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(body, key)),
                Response = info
            };
        }

        await NativeHttp.EnsureSuccessAsync(response, message, client.DefaultRequestHeaders, ct);
        body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var status = String(body, "status")?.ToUpperInvariant();
        var output = String(Property(body, "video"), "url") ?? String(body, "output");
        var metadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(body, key, output is null ? [] : [output]));
        if (status is "QUEUED" or "PROCESSING") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = info };
        if (status == "FAILED")
            return new VideoOperationErrorResult
            {
                Error = ProviderErrorText.Sanitize(String(body, "error"), [key]) ?? "Segmind video generation failed.",
                ProviderMetadata = metadata,
                Response = info
            };
        if (status != "COMPLETED")
            throw new JsonException("Segmind returned an unexpected video operation status.");
        if (string.IsNullOrWhiteSpace(output))
            return new VideoOperationErrorResult
            {
                Error = "Segmind completed the video job without an output URL.",
                ProviderMetadata = metadata,
                Response = info
            };

        using var delivery = clients.CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, output, "video/mp4", InlineLimit, ct);
        return new VideoOperationCompletedResult
        {
            Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
            ProviderMetadata = metadata,
            Response = info
        };
    }

    private static bool ValidModel(string model)
        => !string.IsNullOrWhiteSpace(model) && model is not "." and not ".." && !model.Contains('/') && !model.Contains('\\');

    private static string Encode(string requestId, string model)
        => VideoOperationPrefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoOperation(requestId, model), Json));

    private static (string RequestId, string ModelId) Decode(string operation)
    {
        if (operation.StartsWith(VideoOperationPrefix, StringComparison.Ordinal))
        {
            try
            {
                if (JsonSerializer.Deserialize<VideoOperation>(WebEncoders.Base64UrlDecode(operation[VideoOperationPrefix.Length..]), Json) is { } value
                    && ValidId(value.RequestId) && !string.IsNullOrWhiteSpace(value.ModelId))
                    return (value.RequestId, value.ModelId);
            }
            catch (Exception ex) when (ex is JsonException or FormatException) { }
            throw new ProviderRequestException("Invalid Segmind video operation ID.");
        }

        return ValidId(operation) ? (operation, "") : throw new ProviderRequestException("Invalid Segmind video operation ID.");
    }

    private sealed record VideoOperation(string RequestId, string ModelId);
}
