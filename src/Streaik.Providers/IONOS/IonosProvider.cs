using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class IONOSProviderRegistration
{
    public static IServiceCollection AddIONOS(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, IonosProvider.Id, "https://openai.inference.de-txl.ionos.com/v1/");
        PublicMediaDelivery.AddClient(services, IonosProvider.DeliveryClient);
        return services.AddProvider<IonosProvider>(IonosProvider.Id);
    }
}

internal sealed partial class IonosProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IRerankingProvider, IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "ionos";
    internal const string DeliveryClient = "ionos-media-delivery";
    private const string LightOnOcr = "lightonai/LightOnOCR-2-1B";
    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "query", "documents", "top_n", "topN", "stream" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            if (IsOcrModel(model.Id))
            {
                model.Type = "language";
                if (model.Name == model.Id) model.Name = "LightOnOCR-2-1B";
                model.Description ??= "Multilingual OCR for document images, with Markdown output. Inline PDFs are rendered to images by the gateway.";
                model.ContextWindow ??= 16_384;
            }
            else if (model.Type is null or "model" or "") model.Type = InferType(model.Id);
            yield return model;
        }
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(InferType(model) == "image");

    internal static bool IsOcrModel(string model) => model.Equals(LightOnOcr, StringComparison.OrdinalIgnoreCase);
    internal static bool SupportsNativeResponses(string model) => !IsOcrModel(model)
        && !model.Equals("openai/whisper-large-v3", StringComparison.OrdinalIgnoreCase) && InferType(model) == "language";

    private static string InferType(string model)
    {
        var name = model[(model.LastIndexOf('/') + 1)..];
        if (name.StartsWith("FLUX", StringComparison.OrdinalIgnoreCase) || name.Contains("stable-diffusion", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("-image", StringComparison.OrdinalIgnoreCase)) return "image";
        if (name.Contains("rerank", StringComparison.OrdinalIgnoreCase)) return "reranking";
        return name.Contains("embed", StringComparison.OrdinalIgnoreCase)
            || name.Equals("bge-m3", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var docs = request.Documents?.Values ?? default;
        if (docs.ValueKind != JsonValueKind.Array || docs.GetArrayLength() == 0)
            throw new ProviderRequestException("IONOS reranking requires a nonempty documents.values array.");
        if (request.TopN is < 0) throw new ProviderRequestException("topN must be nonnegative.");

        var payload = ToObject(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields));
        payload["model"] = request.Model;
        payload["query"] = request.Query;
        payload["documents"] = Copy(docs);
        if (request.TopN is { } n) payload["top_n"] = n;

        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(ApiKey()), headers, Json, ct);
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } results)
            throw new JsonException("IONOS reranking response has no results array.");
        var ranking = results.EnumerateArray().Select(item => new RerankingRanking
        {
            Index = item.GetProperty("index").GetInt32(), RelevanceScore = item.GetProperty("relevance_score").GetDouble()
        }).OrderByDescending(item => item.RelevanceScore).Take(request.TopN is > 0 ? request.TopN.Value : int.MaxValue).ToArray();
        return new() { Ranking = ranking, ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Response = new()
        {
            ModelId = request.Model, Id = String(raw, "id"), Body = raw, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!)
        } };
    }
}
