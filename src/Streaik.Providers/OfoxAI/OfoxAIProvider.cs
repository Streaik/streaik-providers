using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OfoxAI;

public static class OfoxAIRegistration
{
    public static IServiceCollection AddOfoxAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OfoxAIProvider.Id, "https://api.ofox.ai/");
        PublicMediaDelivery.AddClient(services, OfoxAIProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<OfoxAIProvider>(OfoxAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class OfoxAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IMessagesProvider,
      IImageModelRoutingProvider, INativeChatOptionsProvider
{
    internal const string Id = "ofoxai";
    internal const string Assets = "ofoxai-assets";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, messagesPath: "anthropic/v1/messages",
        responsesPath: "v1/responses", defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true);

    protected override bool AcceptChatOptionEnvelopes => true;
    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        if (cache.TryGetValue<JsonElement>("ofoxai:public-models", out var cached)) return cached;
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "v1/models", static _ => { }, ct);
        if (catalog.ValueKind != JsonValueKind.Array && Property(catalog, "data").ValueKind != JsonValueKind.Array)
            throw new JsonException("OfoxAI did not return a model catalog.");
        return cache.Set("ofoxai:public-models", catalog, TimeSpan.FromMinutes(10));
    }

    protected override string ReadModelType(JsonElement model)
        => string.Equals(String(model, "type"), "image", StringComparison.OrdinalIgnoreCase)
            || IsKnownImage(String(model, "id") ?? "") ? "image" : "language";

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        if (IsKnownImage(model)) return true;
        // Prefer catalog types for nonstandard IDs without requiring a catalog round trip on every turn.
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) return false;
        try
        {
            await foreach (var item in ListModelsAsync(ct))
                if (string.Equals(item.Id, model, StringComparison.Ordinal)) return item.Type == "image";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        { /* A catalog failure must not block a native text request. */ }
        return false;
    }

    private static bool IsKnownImage(string model)
    {
        var name = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return name.StartsWith("gpt-image-") || name.StartsWith("dall-e-") || name.StartsWith("imagen-")
            || name.StartsWith("flux-") || name.Contains("seedream") || name is "nano-banana" or "nano-banana-pro" or "nano-banana-2"
            || name.Contains("-image-preview") || name.EndsWith("-image", StringComparison.Ordinal);
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("OfoxAI requires an image prompt.");
        if (request.Stream == true) throw new ProviderRequestException("OfoxAI does not support native image streaming.", 422);
        using var client = CreateClient();
        using var delivery = CreateClient(Assets);
        // Some upstream image models reject response_format. Download returned URLs locally by default.
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, ApiKey(), request,
            headers, ct, path: "v1/images/generations", requestDefaultFormat: false);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("OfoxAI does not support image edits on this route.", 422);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
}
