using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class AlemPlusRegistration
{
    public static IServiceCollection AddAlemPlus(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AlemPlusProvider.Id, "https://llm.alem.ai/");
        return services.AddProvider<AlemPlusProvider>(AlemPlusProvider.Id);
    }
}

internal sealed class AlemPlusProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IRerankingProvider
{
    internal const string Id = "alemplus";
    private readonly IModelCredentials? keys = credentials as IModelCredentials;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (keys is null) yield break;
        foreach (var model in StaticModelListing.Read(Id, ct))
            if (!string.IsNullOrWhiteSpace(keys.GetModelKey(Id, model.Id))) yield return model;
    }

    private string Key(string model, string type)
    {
        // Check the catalog before looking up any caller-selected configuration path.
        if (!StaticModelListing.Read(Id, CancellationToken.None).Any(m => m.Id == model && m.Type == type))
            throw new ProviderRequestException("Unknown Alem Plus model for this operation.", 404);
        var key = keys?.GetModelKey(Id, model);
        return !string.IsNullOrWhiteSpace(key) ? key : throw new ProviderCredentialException($"{Id}/{model}");
    }

    protected override Action<HttpRequestHeaders> ChatAuthFor(string model) => NativeHttp.Bearer(Key(model, "language"));

    protected override Task<string> RouteChatAsync(ChatCompletionOptions request, Dictionary<string, JsonElement> payload, CancellationToken ct)
        => request.Model == "gpt-oss" ? Task.FromResult("chat/completions") : base.RouteChatAsync(request, payload, ct);

    protected override Task<(JsonElement Body, Dictionary<string, string?> Headers)> SendEmbeddingAsync(HttpClient client,
        Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => NativeHttp.PostJsonAsync(client, CompatiblePath("embeddings"), body,
            NativeHttp.Bearer(Key(body["model"].GetString()!, "embedding")), headers, Json, ct);

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = Key(request.Model, "reranking");
        var documents = ZenRerank.Documents(request);
        if (request.TopN is < 0 || documents.EnumerateArray().Any(d => d.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("Alem Plus requires text documents and a nonnegative topN.");
        var fields = ReadScoped(Id, request.ProviderOptions, ZenRerank.Controls);
        Set(fields, "model", request.Model);
        Set(fields, "query", request.Query);
        Set(fields, "documents", documents);
        if (request.TopN is { } top) Set(fields, "top_n", top);
        using var client = CreateClient();
        return await ZenRerank.SendAsync(client, Id, CompatiblePath("rerank"), key, request, documents.GetArrayLength(), fields, headers, ct);
    }
}
