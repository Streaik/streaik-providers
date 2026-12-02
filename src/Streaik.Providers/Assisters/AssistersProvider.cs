using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Assisters;

public static class AssistersRegistration
{
    public static IServiceCollection AddAssisters(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AssistersProvider.Id, "https://api.assisters.dev/v1/");
        return services.AddProvider<AssistersProvider>(AssistersProvider.Id);
    }
}

internal sealed class AssistersProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IRerankingProvider
{
    internal const string Id = "assisters";
    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "query", "documents", "top_n", "return_documents" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type == "model")
                model.Type = model.Id.Contains("rerank", StringComparison.OrdinalIgnoreCase) ? "reranking"
                    : model.Id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";
            yield return model;
        }
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var values = request.Documents?.Values ?? default;
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() is < 1 or > 1000)
            throw new ProviderRequestException("Assisters reranking requires 1 to 1000 documents.");
        if (string.IsNullOrWhiteSpace(request.Query)) throw new ProviderRequestException("A reranking query is required.");
        if (request.TopN is <= 0) throw new ProviderRequestException("topN must be positive.");

        var documents = Array(values).Select(item => item.ValueKind switch
        {
            JsonValueKind.String => (object)item.GetString()!,
            JsonValueKind.Object when String(item, "text") is { } text => new { text },
            _ => throw new ProviderRequestException("Assisters documents must be strings or objects with a text field.")
        }).ToArray();
        var payload = ToObject(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields));
        if (request.ProviderOptions?.GetValueOrDefault(Id) is { ValueKind: JsonValueKind.Object } native)
            foreach (var field in native.EnumerateObject())
            {
                if (!field.Name.Equals("return_documents", StringComparison.OrdinalIgnoreCase)) continue;
                if (field.Value.ValueKind == JsonValueKind.Null) payload.Remove("return_documents");
                else if (field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) payload["return_documents"] = field.Value.GetBoolean();
                else throw new ProviderRequestException("return_documents must be a boolean.");
            }
        payload["model"] = request.Model;
        payload["query"] = request.Query;
        payload["documents"] = JsonSerializer.SerializeToNode(documents, Json);
        if (request.TopN is { } top) payload["top_n"] = top;

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(ApiKey()), headers, Json, ct);
        var results = Property(body, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("Assisters returned no reranking results.");
        var ranking = Array(results).Select(item => new RerankingRanking
        {
            Index = item.GetProperty("index").GetInt32(), RelevanceScore = item.GetProperty("relevance_score").GetDouble()
        }).ToArray();
        return new()
        {
            Ranking = ranking, ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { Body = body, Id = String(body, "id"), ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).ToDictionary(pair => pair.Key, pair => pair.Value!) }
        };
    }
}
