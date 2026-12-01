using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AIsaProviderRegistration
{
    public static IServiceCollection AddAIsa(this IServiceCollection services)
    {
        const string address = "https://api.aisa.one/v1/";
        ProviderServiceCollectionExtensions.AddClient(services, AIsaProvider.Id, address);
        ProviderServiceCollectionExtensions.AddClient(services, AIsaProvider.AssetClient, address);
        return services.AddProvider<AIsaProvider>(AIsaProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class AIsaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IMessagesProvider, IRerankingProvider,
      IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "aisa";
    internal const string AssetClient = "aisa-assets";
    private const string Reranker = "jina-reranker-v3";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");
    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var foundReranker = false;
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (string.Equals(model.Id, Reranker, StringComparison.OrdinalIgnoreCase))
            {
                if (foundReranker) continue;
                foundReranker = true;
                model.Type = "reranking";
                if (model.OwnedBy == Id) model.OwnedBy = "Jina AI";
            }
            yield return model;
        }
        if (!foundReranker) yield return new Model { Id = Reranker, Name = Reranker, Type = "reranking", OwnedBy = "Jina AI" };
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Query)) throw new ProviderRequestException("AIsa reranking requires a query.");
        if (request.TopN is <= 0) throw new ProviderRequestException("topN must be positive.");
        if (request.Documents?.Values is not { ValueKind: JsonValueKind.Array } documents || documents.GetArrayLength() == 0
            || documents.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("AIsa reranking requires a nonempty array of text documents.");

        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields);
        payload["documents"] = documents;
        payload["model"] = JsonSerializer.SerializeToElement(request.Model);
        payload["query"] = JsonSerializer.SerializeToElement(request.Query);
        if (request.TopN is int top) payload["top_n"] = JsonSerializer.SerializeToElement(top);

        using var client = CreateClient();
        var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(ApiKey()), headers, Json, ct);
        var ranking = Array(Property(body, "results")).Select(item => new RerankingRanking
        {
            Index = Property(item, "index") is { ValueKind: JsonValueKind.Number } index && index.TryGetInt32(out var value) ? value : 0,
            RelevanceScore = Number(item, "relevance_score") ?? Number(item, "score") ?? 0
        }).OrderByDescending(item => item.RelevanceScore).ToArray();
        return new()
        {
            Ranking = ranking,
            Warnings = string.Equals(request.Documents.Type, "text", StringComparison.OrdinalIgnoreCase)
                ? [] : [new { type = "unsupported", feature = "documents.type", details = "AIsa rerank accepts text documents." }],
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { Id = String(body, "id"), ModelId = String(body, "model") ?? request.Model,
                Timestamp = DateTime.UtcNow, Body = body, Headers = SafeHeaders(responseHeaders) }
        };
    }

    private static double? Number(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var value) ? value : null;

    private static Dictionary<string, string> SafeHeaders(Dictionary<string, string?> headers)
        => NativeHttp.SafeResponseMetadataHeaders(headers).Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase);
}
