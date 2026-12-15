using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class ZenMuxRegistration
{
    public static IServiceCollection AddZenMux(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ZenMuxProvider.Id, "https://zenmux.ai/api/v1/");
        PublicMediaDelivery.AddClient(services, ZenMuxProvider.Id + "-assets");
        return services.AddProvider<ZenMuxProvider>(ZenMuxProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class ZenMuxProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : ZenAudioEndpoints(clients, credentials, Id, "", nativeStreaming: true), IResponsesProvider, IMessagesProvider, IRerankingProvider
{
    internal const string Id = "zenmux";
    protected override bool HasPublicCatalog => true;
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricings");
        decimal? Rate(string field) => Array(Property(pricing, field))
            .Where(tier => String(tier, "unit") == "perMTokens")
            .Select(tier => ProviderPrices.TokenPrice(Property(tier, "value")) / 1_000_000m).FirstOrDefault();
        return Rate("prompt") is >= 0 and var input && Rate("completion") is >= 0 and var output
            ? new() { Input = input, Output = output } : null;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is null or "model" or "other" or "chat") model.Type = ZenModelType.For(model.Id);
            yield return model;
        }
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = ZenRerank.Documents(request);
        var kind = request.Documents!.Type?.ToLowerInvariant();
        if (kind is not ("text" or "image" or "video") || request.TopN is <= 0)
            throw new ProviderRequestException("ZenMux reranking requires text, image, or video documents and a positive topN when supplied.");
        var input = Array(documents).Select(item => kind == "text" && item.ValueKind == JsonValueKind.String
            || kind != "text" && item.ValueKind == JsonValueKind.Object ? item
            : kind != "text" && item.ValueKind == JsonValueKind.String ? JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [kind] = item }, Json)
            : throw new ProviderRequestException("Invalid ZenMux reranking document.")).ToArray();
        var options = ReadScoped(Id, request.ProviderOptions, ZenRerank.Controls);
        if (options.Remove("parameters", out var native))
        {
            if (native.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("ZenMux rerank parameters must be an object.");
            foreach (var field in ReadFlat(Id, native.EnumerateObject().ToDictionary(field => field.Name, field => field.Value), ZenRerank.Controls))
                options[field.Key] = field.Value;
        }
        if (request.TopN is { } top) Set(options, "top_n", top);
        using var client = CreateClient();
        return await ZenRerank.SendAsync(client, Id, "rerank", ApiKey(), request, documents.GetArrayLength(),
            new { model = request.Model, input = new { query = kind == "text" ? (object)request.Query : new { text = request.Query }, documents = input }, parameters = options }, headers, ct);
    }
}
