using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ScalewayProviderRegistration
{
    public static IServiceCollection AddScaleway(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ScalewayProvider.Id, "https://api.scaleway.ai/v1/");
        return services.AddProvider<ScalewayProvider>(ScalewayProvider.Id);
    }
}

internal sealed class ScalewayProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IRerankingProvider,
      ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "scaleway";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id);
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, encodeNestedMultipart: false);
    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type == "model") model.Type = model.Id switch
            {
                var name when IsTranscriptionModel(name) => "transcription",
                var name when name.Contains("rerank", StringComparison.OrdinalIgnoreCase) => "reranking",
                var name when name.Contains("embed", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("bge-multilingual-gemma2", StringComparison.OrdinalIgnoreCase) => "embedding",
                _ => "language"
            };
            yield return model;
        }
    }

    public bool IsSpeechModel(string model) => false;

    public bool IsTranscriptionModel(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase)
        || model.Contains("voxtral", StringComparison.OrdinalIgnoreCase);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(NormalizeInput(request), headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(NormalizeInput(request), headers, ct);

    private static ResponseRequest NormalizeInput(ResponseRequest request)
    {
        if (request.Input?.Items is { } items)
            foreach (var item in items.OfType<ResponseInputMessage>())
                if (item.Role == ResponseRole.Assistant && item.Content.Parts is { } parts && parts.Any(part => part is OutputTextPart))
                    item.Content = new ResponseMessageContent(parts.Select(part => part is OutputTextPart output ? new InputTextPart(output.Text) : part));
        return request;
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var docs = request.Documents?.Values ?? default;
        if (docs.ValueKind != JsonValueKind.Array || docs.GetArrayLength() == 0 || Array(docs).Any(doc => doc.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("Scaleway reranking requires a nonempty array of strings.");
        if (string.IsNullOrWhiteSpace(request.Query)) throw new ProviderRequestException("A reranking query is required.");
        if (request.TopN is <= 0) throw new ProviderRequestException("topN must be positive.");
        var payload = ToObject(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields));
        payload["model"] = request.Model;
        payload["query"] = request.Query;
        payload["documents"] = Copy(docs);
        if (request.TopN is { } n) payload["top_n"] = n;
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", payload, Bearer(key), headers, Json, ct);
        var results = Property(raw, "results");
        if (results.ValueKind != JsonValueKind.Array) throw new JsonException("Scaleway reranking response has no results array.");
        var ranking = Array(results).Select(item => new RerankingRanking
        {
            Index = item.GetProperty("index").GetInt32(), RelevanceScore = item.GetProperty("relevance_score").GetDouble()
        }).OrderByDescending(item => item.RelevanceScore).Take(request.TopN ?? int.MaxValue).ToArray();
        var metadata = NativeMediaOptions.SafeResult(raw, key);
        return new() { Ranking = ranking, ProviderMetadata = NativeMediaOptions.Metadata(Id, metadata), Response = new()
        {
            ModelId = request.Model, Id = String(raw, "id"), Body = metadata, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!)
        } };
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct);
}
