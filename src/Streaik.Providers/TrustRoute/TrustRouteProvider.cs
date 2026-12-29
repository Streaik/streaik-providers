using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class TrustRouteRegistration
{
    public static IServiceCollection AddTrustRoute(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TrustRouteProvider.Id, "https://api.trustroute.ch/v1/");
        PublicMediaDelivery.AddClient(services, TrustRouteProvider.Assets);
        InferenceResponseHeaders.Register(services, TrustRouteProvider.Id, "X-TrustRoute-Sovereign", "X-TrustRoute-Tier",
            "X-TrustRoute-Processing", "X-TrustRoute-Provider", "X-TrustRoute-Request-Id", "X-RateLimit-Limit", "X-RateLimit-Remaining");
        return services.AddProvider<TrustRouteProvider>(TrustRouteProvider.Id, TrustRouteProvider.Classification);
    }
}

internal sealed class TrustRouteProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IRerankingProvider, IImageModelRoutingProvider,
      ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "trustroute", Assets = "trustroute-assets", Classification = "X-Data-Classification";
    private readonly CompatibleTranscriptionEndpoints transcripts = new(clients, credentials, Id, path: "audio/transcriptions",
        batchResponseFormat: null, includeResponseMetadata: true, sanitizeResponseMetadata: true, legacyMetadata: true, errorCode: Code);
    private JsonElement? catalog;

    private static string? Code(JsonElement body) => String(Property(body, "error"), "code");
    protected override Func<JsonElement, string?> NativeErrorCode => Code;
    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => ListModelsAsync(new Dictionary<string, string>(), ct);

    internal async IAsyncEnumerable<Model> ListModelsAsync(IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        if (catalog is null)
        {
            using var client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "models");
            request.Headers.Authorization = new("Bearer", ApiKey());
            NativeHttp.ApplyHeaders(request, headers);
            using var response = await NativeHttp.SendAsync(client, request, ct, errorCode: Code);
            catalog = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        }
        foreach (var row in Array(Property(catalog.Value, "data")))
        {
            var detail = Property(row, Id);
            var type = String(detail, "kind") switch
            {
                "chat" or "code" => "language", "embedding" => "embedding", "rerank" or "reranking" => "reranking",
                "image" => "image", "speech" or "transcription" => "transcription", _ => null
            };
            if (type is null || String(row, "id") is not { Length: > 0 } model) continue;
            // Catalog sovereignty is not a guarantee about which route ultimately serves a request.
            var facts = new[] { "provider", "jurisdiction", "sovereignty_tier", "processing_scope", "sovereign_throughout", "fallbacks" }
                .Where(name => detail.TryGetProperty(name, out _)).Select(name => $"{name}: {detail.GetProperty(name)}");
            yield return new() { Id = model, Name = String(detail, "name") ?? model, OwnedBy = String(row, "owned_by") ?? Id,
                Created = ProviderModelJson.ReadCreated(row), Type = type, ContextWindow = ReadContextWindow(detail),
                Description = string.Join(", ", facts) };
        }
    }

    internal async Task<string?> ResolveAsync(string model, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model.StartsWith("@preset/", StringComparison.Ordinal)) return "language";
        await foreach (var item in ListModelsAsync(headers, ct)) if (item.Id == model) return item.Type;
        return null; // Let the upstream distinguish unknown models from policy refusals.
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => await ResolveAsync(model, new Dictionary<string, string>(), ct) == "image";

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await CompatibleInferenceProvider.RerankAsync(client, Id, ApiKey(), request, headers, ct, errorCode: Code);
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var assets = CreateClient(Assets);
        return await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, assets, Id, ApiKey(), request, headers, ct,
            requestDefaultFormat: false, errorCode: Code);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("TrustRoute supports image generation only.", 422);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcripts.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => request["stream"] == "true" ? throw new ProviderRequestException("TrustRoute transcription is batch only.", 422)
            : transcripts.NativeAsync(model, request, headers, ct);
}
