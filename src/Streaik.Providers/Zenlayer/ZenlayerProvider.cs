using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class ZenlayerRegistration
{
    public static IServiceCollection AddZenlayer(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ZenlayerProvider.Id, "https://gateway.theturbo.ai/");
        PublicMediaDelivery.AddClient(services, ZenlayerProvider.Id + "-assets");
        return services.AddProvider<ZenlayerProvider>(ZenlayerProvider.Id);
    }
}

internal sealed partial class ZenlayerProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : ZenAudioEndpoints(clients, credentials, Id, "v1/", nativeStreaming: false), IRerankingProvider
{
    internal const string Id = "zenlayer";

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);

    protected override ModelPricing? Pricing(JsonElement model)
        => ProviderPrices.ReadPair(Property(model, "pricing"), "input", "output");

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is null or "model" or "other" or "chat") model.Type = ZenModelType.For(model.Id);
            yield return model;
        }
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = ZenRerank.Documents(request);
        if (request.TopN is < 0) throw new ProviderRequestException("Zenlayer rerank requires a nonnegative topN when supplied.");
        var fields = ReadScoped(Id, request.ProviderOptions, ZenRerank.Controls);
        Set(fields, "model", request.Model);
        Set(fields, "query", request.Query);
        Set(fields, "documents", documents);
        if (request.TopN is { } top) Set(fields, "top_n", top);
        using var client = CreateClient();
        return await ZenRerank.SendAsync(client, Id, "v2/rerank", ApiKey(), request, documents.GetArrayLength(), fields, headers, ct);
    }
}
