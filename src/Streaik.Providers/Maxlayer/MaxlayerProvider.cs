using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MaxlayerRegistration
{
    public static IServiceCollection AddMaxlayer(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MaxlayerProvider.Id, "https://inference.maxlayer.cloud/v1/");
        PublicMediaDelivery.AddClient(services, MaxlayerProvider.Assets);
        return services.AddProvider<MaxlayerProvider>(MaxlayerProvider.Id);
    }
}

internal sealed class MaxlayerProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "maxlayer";
    internal const string Assets = "maxlayer-assets";
    private static readonly HashSet<string> ImageOverrides = new(StringComparer.Ordinal) { "output_format", "response_format" };

    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type == "model") model.Type = IsImageId(model.Id) ? "image"
                : model.Id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";
            yield return model;
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        try
        {
            await foreach (var entry in ListModelsAsync(ct))
                if (entry.Id == model) return string.Equals(entry.Type, "image", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException) { }
        return IsImageId(model);
    }

    private static bool IsImageId(string model)
    {
        var name = model[(model.LastIndexOf('/') + 1)..];
        return name.StartsWith("flux", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("dall-e", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("stable-diffusion", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("gpt-image", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("imagen", StringComparison.OrdinalIgnoreCase);
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: ImageOverrides);
        // The upstream endpoint only returns buffered results. Completion events are emitted by the existing adapter.
        payload.Remove("stream");
        var explicitUrl = request.Stream != true && StringValue("response_format") == "url";
        NativeMediaOptions.Set(payload, "response_format", explicitUrl ? "url" : "b64_json");
        var key = ApiKey();
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, "images", payload, Bearer(key), headers, Json, ct);
        var fallbackFormat = (String(body, "format") ?? StringValue("output_format"))?.Trim().ToLowerInvariant();
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(body, key), Id, fallbackFormat ?? "png", wrapProviderMetadata: true);
        if (!explicitUrl)
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;

        string? StringValue(string name) => payload.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Maxlayer does not support image edits.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Maxlayer does not support image edits.", 422);
}
