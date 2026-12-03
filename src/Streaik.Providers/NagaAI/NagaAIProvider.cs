using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NagaAIProviderRegistration
{
    public static IServiceCollection AddNagaAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NagaAIProvider.Id, "https://api.naga.ac/v1/");
        return services.AddProvider<NagaAIProvider>(NagaAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class NagaAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider,
      ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "nagaai";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    protected override ModelPricing? Pricing(JsonElement model)
        => ProviderPrices.ReadPair(Property(model, "pricing"), "per_input_token", "per_output_token");

    public bool IsSpeechModel(string model)
    {
        var name = model.Split('/')[^1].ToLowerInvariant();
        return name.Split('-', '_', '.').Contains("tts") || name.Contains("text-to-speech", StringComparison.Ordinal);
    }

    public bool IsTranscriptionModel(string model)
        => model.Contains("whisper", StringComparison.OrdinalIgnoreCase) || model.EndsWith("-transcribe", StringComparison.OrdinalIgnoreCase);

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        var name = model.Split('/')[^1].ToLowerInvariant();
        return Task.FromResult(name.StartsWith("dall-e", StringComparison.Ordinal) || name.StartsWith("flux", StringComparison.Ordinal)
            || name.StartsWith("imagen", StringComparison.Ordinal) || name.Contains("gpt-image", StringComparison.Ordinal)
            || name.Contains("image-preview", StringComparison.Ordinal) || name.Contains("stable-diffusion", StringComparison.Ordinal));
    }
}
