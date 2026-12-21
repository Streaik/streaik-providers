using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CloudflareServiceCollectionExtensions
{
    public static IServiceCollection AddCloudflare(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CloudflareProvider.Id, (sp, client) =>
        {
            var supplied = sp.RequestSetting(CloudflareProvider.Id, "AccountId");
            var account = supplied ?? sp.GetRequiredService<IConfiguration>()["Providers:cloudflare:AccountId"]?.Trim();
            if (supplied is not null && (supplied.Length != 32 || !supplied.All(char.IsAsciiHexDigit)))
                throw new ProviderRequestException("Cloudflare AccountId must be 32 hexadecimal characters.");
            if (string.IsNullOrEmpty(account) || !account.All(char.IsAsciiHexDigit))
                throw new ProviderRequestException("Configure the Cloudflare Workers AI account ID.", 503);
            client.BaseAddress = new Uri($"https://api.cloudflare.com/client/v4/accounts/{account}/ai/v1/");
        });
        return services.AddProvider<CloudflareProvider>(CloudflareProvider.Id);
    }
}

internal sealed partial class CloudflareProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IRerankingProvider, IDecisionsProvider,
        IImageModelRoutingProvider
{
    internal const string Id = "cloudflare";
    private static readonly HashSet<string> GptOssResponseModels = new(StringComparer.OrdinalIgnoreCase)
    { "@cf/openai/gpt-oss-120b", "@cf/openai/gpt-oss-20b" };
    private static readonly HashSet<string> ReservedRerankFields = new(StringComparer.OrdinalIgnoreCase)
    { "model", "query", "documents", "top_n", "topN", "top_k", "contexts" };
    private readonly BearerTextEndpoints text = new(clients, credentials, Id);

    internal static bool SupportsResponses(string? model) => model is not null && GptOssResponseModels.Contains(model);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            var leaf = model.Id[(model.Id.LastIndexOf('/') + 1)..];
            if (model.Type == "model" && leaf.StartsWith("bge-reranker", StringComparison.OrdinalIgnoreCase))
                model.Type = "reranking";
            else if (model.Type == "model" && leaf.StartsWith("bge-", StringComparison.OrdinalIgnoreCase))
                model.Type = "embedding";
            else if (model.Type == "model" && leaf.StartsWith("clef", StringComparison.OrdinalIgnoreCase))
                model.Type = "decision";
            else if (model.Type == "model" && IsImageModel(model.Id))
                model.Type = "image";
            yield return model;
        }
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ValidateResponseModel(request.Model);
        return text.CreateResponseAsync(request, headers, ct);
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ValidateResponseModel(request.Model);
        throw new ProviderRequestException("Cloudflare Workers AI supports only non-streaming Responses API calls for GPT-OSS models.");
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Query) || request.Documents?.Values is not { ValueKind: JsonValueKind.Array } documents
            || documents.GetArrayLength() == 0)
            throw new ProviderRequestException("Cloudflare reranking requires a query and a non-empty documents array.");

        var contexts = documents.EnumerateArray().Select((document, index) =>
        {
            var text = document.ValueKind == JsonValueKind.String ? document.GetString() : String(document, "text");
            if (string.IsNullOrWhiteSpace(text))
                throw new ProviderRequestException($"Cloudflare reranking document at index {index} must be a non-empty string.");
            return new Dictionary<string, object?> { ["text"] = text };
        }).ToArray();

        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, ReservedRerankFields)
            .ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.OrdinalIgnoreCase);
        payload["query"] = request.Query;
        payload["contexts"] = contexts;
        if (request.TopN is { } top) payload["top_k"] = top;

        using var client = CreateClient();
        var key = ApiKey();
        var path = $"../run/{request.Model}";
        var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, path, payload, NativeHttp.Bearer(key), headers, Json, ct);

        var root = Property(body, "result").ValueKind == JsonValueKind.Object ? Property(body, "result") : body;
        var rows = Property(root, "response").ValueKind == JsonValueKind.Array ? Property(root, "response")
            : root.ValueKind == JsonValueKind.Array ? root : default;
        if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Cloudflare reranking returned no response array.");

        var ranking = rows.EnumerateArray().Select(row =>
        {
            var id = Property(row, "id");
            var score = Property(row, "score");
            if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var index))
                throw new JsonException("Cloudflare reranking response is missing a document index.");
            if (score.ValueKind != JsonValueKind.Number || !score.TryGetDouble(out var relevance))
                throw new JsonException("Cloudflare reranking response is missing a relevance score.");
            return new RerankingRanking { Index = index, RelevanceScore = relevance };
        }).ToArray();

        var safe = NativeMediaOptions.SafeResult(body, key);
        return new()
        {
            Ranking = request.TopN is { } limit ? ranking.Take(limit).ToArray() : ranking,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Warnings = string.Equals(request.Documents.Type, "text", StringComparison.OrdinalIgnoreCase) ? []
                : [new { type = "unsupported", feature = "documents.type", details = "Cloudflare reranking accepts text documents." }],
            Response = new()
            {
                Id = String(root, "id"),
                ModelId = request.Model,
                Timestamp = DateTime.UtcNow,
                Body = safe,
                Headers = NativeHttp.SafeResponseMetadataHeaders(responseHeaders).Where(pair => pair.Value is not null)
                    .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase)
            }
        };
    }

    private static void ValidateResponseModel(string? model)
    {
        if (!SupportsResponses(model))
            throw new ProviderRequestException("Cloudflare Workers AI Responses API supports only '@cf/openai/gpt-oss-120b' and '@cf/openai/gpt-oss-20b'.");
    }
}
