using Microsoft.Extensions.DependencyInjection;
using Streaik.Vercel.Models;

namespace Streaik.Providers.TensorX;

public static class TensorXRegistration
{
    public static IServiceCollection AddTensorX(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TensorXProvider.Id, "https://api.tensorx.ai/v1/");
        return services.AddProvider<TensorXProvider>(TensorXProvider.Id, "anthropic-version", "anthropic-beta", "x-request-id");
    }
}

internal sealed partial class TensorXProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleBatchGatewayAudio(clients, credentials, Id, defaultSpeechFormat: "mp3"), IStreamingTranscriptionProvider
{
    internal const string Id = "tensorx";

    // AIHappey translated Responses to Chat Completions; Streaik's existing bridge does that
    // when no native Responses capability is registered.
    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => Transcriptions.StreamAsync(request, headers, ct, emulateStreaming: true);
}
