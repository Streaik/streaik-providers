using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.MumeAI;

public static class MumeAIProviderRegistration
{
    public static IServiceCollection AddMumeAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MumeAIProvider.Id, "https://mume.ai/api/v1/");
        PublicMediaDelivery.AddClient(services, MumeAIProvider.Assets);
        return services.AddProvider<MumeAIProvider>(MumeAIProvider.Id);
    }
}

internal sealed partial class MumeAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IImageProvider, IStreamingImagesProvider,
        IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IVideoProvider
{
    internal const string Id = "mumeai", Assets = "mumeai-assets";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id,
        path: "audio/transcriptions", includeResponseMetadata: true, batchResponseFormat: null,
        sanitizeResponseMetadata: true, acceptPlainText: true, legacyMetadata: true, bracketBatchArrays: false);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        if (ProviderPrices.ReadPair(pricing, "prompt_per_million", "completion_per_million") is not { } rates) return null;
        rates.Input /= 1_000_000m;
        rates.Output /= 1_000_000m;
        return rates;
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);
}
