using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ZyloAPI;

public static class ZyloAPIRegistration
{
    public static IServiceCollection AddZyloAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ZyloAPIProvider.Id, "https://api.zyloai.net/v1/");
        PublicMediaDelivery.AddClient(services, ZyloAPIProvider.Assets);
        return services.AddProvider<ZyloAPIProvider>(ZyloAPIProvider.Id);
    }
}

internal sealed class ZyloAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "zyloapi";
    internal const string Assets = Id + "-assets";
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "partial_images", "response_format" };

    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            model.Type = model.Type?.ToLowerInvariant() switch
            {
                "image" or "image_generation" or "text-to-image" => "image",
                null or "model" => KnownImageModel(model.Id) ? "image" : "language",
                _ => model.Type
            };
            yield return model;
        }
    }

    private static bool KnownImageModel(string model)
        => model.Split('/')[^1] is var name && (name.StartsWith("gpt-image-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("dall-e-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("imagen-", StringComparison.OrdinalIgnoreCase));

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        if (KnownImageModel(model)) return true;
        await foreach (var entry in ListModelsAsync(ct))
            if (entry.Id == model) return entry.Type == "image";
        return false;
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, headers, inline: !string.Equals(request.ResponseFormat, "url", StringComparison.OrdinalIgnoreCase), ct);

    private async Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        bool inline, CancellationToken ct)
    {
        var payload = ToObject(request);
        foreach (var name in request.AdditionalProperties?.Keys ?? Enumerable.Empty<string>()) payload.Remove(name);
        foreach (var (name, value) in NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls))
            payload[name] = Copy(value);
        payload["model"] = request.Model;
        payload["prompt"] = request.Prompt;
        payload.Remove("stream");
        payload.Remove("partial_images");
        payload["response_format"] = inline ? "b64_json" : "url";
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "images/generations", payload, Bearer(key), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, request.OutputFormat ?? "png", wrapProviderMetadata: true);
        if (inline)
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("ZyloAPI image editing is not supported.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateAsync(request, headers, inline: true, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("ZyloAPI image editing is not supported.", 422);
}
