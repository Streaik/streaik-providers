using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.NEARAI;

public static class NEARAIRegistration
{
    public static IServiceCollection AddNEARAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NEARAIProvider.Id, "https://cloud-api.near.ai/v1/");
        PublicMediaDelivery.AddClient(services, NEARAIProvider.Assets);
        return services.AddProvider<NEARAIProvider>(NEARAIProvider.Id);
    }
}

internal sealed partial class NEARAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IRerankingProvider,
      ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "nearai", Assets = Id + "-assets";
    private static readonly HashSet<string> RerankControls = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };
    private readonly CompatibleTranscriptionEndpoints _transcriptions = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true);

    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (Has(model.Id, "embed") || model.Type == "embedding") continue;
            if (model.Type is null or "model" or "other") model.Type = IsTranscriptionModel(model.Id) ? "transcription"
                : Has(model.Id, "rerank") ? "reranking" : IsImageModel(model.Id) ? "image" : "language";
            yield return model;
        }
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        return ProviderPrices.TokenPrice(Property(pricing, "input")) is >= 0 and var input
            && ProviderPrices.TokenPrice(Property(pricing, "output")) is >= 0 and var output
            ? new() { Input = input / 1_000_000m, Output = output / 1_000_000m } : null;
    }

    private static bool Has(string model, string marker) => model.Contains(marker, StringComparison.OrdinalIgnoreCase);
    private static bool IsImageModel(string model) => Has(model, "flux") || Has(model, "image") || Has(model, "stable-diffusion");

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => Has(model, "whisper") || Has(model, "transcription") || Has(model, "speech-to-text");

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (string.IsNullOrWhiteSpace(request.Query) || documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0
            || Array(documents).Any(doc => doc.ValueKind != JsonValueKind.String) || request.TopN is <= 0)
            throw new ProviderRequestException("NEAR AI requires a query, a nonempty array of text documents, and a positive topN when supplied.");

        var fields = ReadScoped(Id, request.ProviderOptions, RerankControls);
        Set(fields, "model", request.Model);
        Set(fields, "query", request.Query);
        Set(fields, "documents", documents);
        if (request.TopN is { } top) Set(fields, "top_n", top);

        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", fields, Bearer(key), headers, Json, ct);
        var results = Property(raw, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("NEAR AI returned no reranking results array.");
        var ranking = Array(results).Select(item =>
        {
            if (Property(item, "index") is not { ValueKind: JsonValueKind.Number } index || !index.TryGetInt32(out var i)
                || i < 0 || i >= documents.GetArrayLength() || Property(item, "relevance_score") is not { ValueKind: JsonValueKind.Number } score
                || !score.TryGetDouble(out var relevance) || !double.IsFinite(relevance))
                throw new JsonException("NEAR AI returned an invalid reranking entry.");
            return new RerankingRanking { Index = i, RelevanceScore = relevance };
        }).ToArray();
        var safe = SafeResult(raw, key);
        return new() { Ranking = ranking.Take(request.TopN ?? int.MaxValue).ToArray(), ProviderMetadata = Metadata(Id, safe),
            Response = new() { Id = String(safe, "id"), ModelId = String(safe, "model") ?? request.Model, Body = safe,
                Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
                    .Where(header => header.Value is not null).ToDictionary(header => header.Key, header => header.Value!) } };
    }
}
