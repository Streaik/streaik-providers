using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class FriendliRegistration
{
    public static IServiceCollection AddFriendli(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FriendliProvider.Id, "https://api.friendli.ai/serverless/v1/");
        return services.AddProvider<FriendliProvider>(FriendliProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class FriendliProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages"), ITranscriptionProvider,
        IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider, IResponsesProvider
{
    internal const string Id = "friendli";
    private static readonly HashSet<string> NoReservedOptions = [];

    private readonly BearerTextEndpoints _text = new(clients, credentials, Id);
    private readonly CompatibleTranscriptionEndpoints _audio = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, encodeNestedMultipart: true);

    public new Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public new IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        CancellationToken ct) => _text.StreamResponseAsync(request, headers, ct);

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model.StartsWith("openai/whisper-", StringComparison.OrdinalIgnoreCase);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await _audio.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        if (result.ProviderMetadata?.TryGetValue(Id, out var body) == true)
        {
            var usage = Property(body, "usage");
            foreach (var name in new[] { "input_audio_length_ms", "processed_audio_length_ms" })
                if (Property(usage, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var milliseconds)
                    && double.IsFinite(milliseconds) && milliseconds >= 0)
                {
                    result.DurationInSeconds ??= milliseconds / 1000;
                    break;
                }
        }
        result.Language ??= language;
        if (result.Language is null && NativeMediaOptions.Read(Id, options, NoReservedOptions).TryGetValue("language", out var configured)
            && configured.ValueKind == JsonValueKind.String) result.Language = configured.GetString();
        return result;
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => _audio.StreamAsync(request, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => _audio.NativeAsync(model, request, headers, ct, bracketArrays: true);
}
