using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Porten;

public static class PortenRegistration
{
    public static IServiceCollection AddPorten(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PortenProvider.Id, "https://porten.ai/v1/");
        PublicMediaDelivery.AddClient(services, PortenProvider.DeliveryClient);
        return services.AddProvider<PortenProvider>(PortenProvider.Id);
    }
}

internal sealed class PortenProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "porten";
    internal const string DeliveryClient = Id + "-assets";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var body = await FetchModelsAsync(key, ct);
        if (Property(body, "data") is not { ValueKind: JsonValueKind.Array } rows)
            throw new JsonException("Expected a Porten model data array.");
        foreach (var row in rows.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (String(row, "id") is not { } native || string.IsNullOrWhiteSpace(native)) continue;
            var id = native.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase) ? native[(Id.Length + 1)..] : native;
            if (id.Length == 0) continue;
            var features = Array(Property(row, "features")).Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!).ToArray();
            yield return new()
            {
                Id = id, Name = String(row, "name") ?? id, OwnedBy = String(row, "owned_by") ?? Id,
                Created = ProviderModelJson.ReadCreated(row), Description = String(row, "description"),
                Tags = features,
                ContextWindow = Property(row, "context_length") is { ValueKind: JsonValueKind.Number } context
                    && context.TryGetInt32(out var length) && length > 0 ? length : null,
                Type = features.Contains("chat", StringComparer.OrdinalIgnoreCase) ? "language"
                    : features.Any(f => f.ToLowerInvariant() is "image_generation" or "image-generation" or "image") ? "image"
                    : features.Any(f => f.ToLowerInvariant() is "embedding" or "embeddings") ? "embedding" : ModelType(id)
            };
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        try
        {
            await foreach (var item in ListModelsAsync(ct))
                if (item.Id == model) return item.Type == "image";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            // Catalog errors must not block inference with an explicitly selected model.
        }
        return ModelType(model) == "image";
    }

    private static string ModelType(string id) => id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding"
        : id.Contains("flux", StringComparison.OrdinalIgnoreCase) || id.Contains("stable-diffusion", StringComparison.OrdinalIgnoreCase)
            || id.Contains("-image", StringComparison.OrdinalIgnoreCase) ? "image" : "language";

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => GenerateAsync(request, headers, false, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => throw UnsupportedEdit();

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateAsync(request, headers, true, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => throw UnsupportedEdit();

    private async Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, legacyMetadata: true);
        fields.Remove("stream");
        fields.Remove("partial_images");
        var inline = stream || !fields.TryGetValue("response_format", out var mode) || mode.ValueKind != JsonValueKind.String || mode.GetString() != "url";
        if (inline) fields["response_format"] = JsonSerializer.SerializeToElement("b64_json");
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "images/generations", fields, Bearer(key), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, request.OutputFormat ?? "png", wrapProviderMetadata: true);
        if (inline)
        {
            using var delivery = CreateClient(DeliveryClient);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    private static ProviderRequestException UnsupportedEdit() => new("Porten does not support image editing.", 422);
}
