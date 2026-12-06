using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;

namespace Streaik.Providers;

public static class EvrocProviderRegistration
{
    public static IServiceCollection AddEvroc(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EvrocProvider.Id, "https://models.think.evroc.com/v1/");
        return services.AddProvider<EvrocProvider>(EvrocProvider.Id);
    }
}

internal sealed class EvrocProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), ITranscriptionProvider,
        IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "evroc";
    private readonly CompatibleTranscriptionEndpoints transcriptions = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, sanitizeResponseMetadata: true);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is null or "model")
                model.Type = model.Id.Contains("whisper", StringComparison.OrdinalIgnoreCase) ? "transcription"
                    : model.Id.Contains("embed", StringComparison.OrdinalIgnoreCase) || model.Id.Contains("e5-", StringComparison.OrdinalIgnoreCase)
                        ? "embedding" : "language";
            yield return model;
        }
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.StreamAsync(request, headers, ct, emulateStreaming: true);
}
