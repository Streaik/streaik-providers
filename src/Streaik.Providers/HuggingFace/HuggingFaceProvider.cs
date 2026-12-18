using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HuggingFaceProviderRegistration
{
    public static IServiceCollection AddHuggingFace(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HuggingFaceProvider.Id, "https://router.huggingface.co/");
        return services.AddProvider<HuggingFaceProvider>(HuggingFaceProvider.Id);
    }
}

internal sealed partial class HuggingFaceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), ISpeechProvider, ITranscriptionProvider,
      IDecisionsProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "huggingface";
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "v1/audio/transcriptions", includeResponseMetadata: true);

    public bool IsSpeechModel(string model)
        => model.Contains("kokoro", StringComparison.OrdinalIgnoreCase)
            || model.Contains("tts", StringComparison.OrdinalIgnoreCase)
            || model.Contains("text-to-speech", StringComparison.OrdinalIgnoreCase);

    public bool IsTranscriptionModel(string model)
        => model.Contains("whisper", StringComparison.OrdinalIgnoreCase)
            || model.Contains("asr", StringComparison.OrdinalIgnoreCase)
            || model.Contains("speech-to-text", StringComparison.OrdinalIgnoreCase);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        var auth = ChatAuth();
        return SpeechWire.SendAsync(CreateClient(), Id, payload, auth, headers, SpeechWire.Format(request.ResponseFormat), false, ct, "v1/audio/speech");
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (string.Equals(model.Type, "audio", StringComparison.OrdinalIgnoreCase))
                model.Type = IsTranscriptionModel(model.Id) ? "transcription" : IsSpeechModel(model.Id) ? "speech" : "audio";
            yield return model;
        }
    }
}
