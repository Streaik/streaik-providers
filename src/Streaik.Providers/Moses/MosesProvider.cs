using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MosesProviderRegistration
{
    public static IServiceCollection AddMoses(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MosesProvider.Id, "https://moses-ai.com/");
        return services.AddProvider<MosesProvider>(MosesProvider.Id);
    }
}

internal sealed class MosesProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider,
    IStreamingSpeechProvider, ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "moses";
    private static readonly Regex VoiceId = new(@"\A(?:[a-z]+/)?(?:clone:)?[a-zA-Z0-9_-]{1,128}\z", RegexOptions.CultureInvariant);
    private readonly CompatibleTranscriptionEndpoints transcriptions = new(clients, credentials, Id, "stt/v1/audio/transcriptions",
        includeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true, sanitizeResponseMetadata: true,
        preserveJsonMultipart: true);

    public bool IsSpeechModel(string model) => model == "tts" || Voice(model) is not null;
    public bool IsTranscriptionModel(string model) => model == "stt";
    private static string? Voice(string model) => model.StartsWith("tts/", StringComparison.Ordinal) && VoiceId.IsMatch(model[4..]) ? model[4..] : null;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct)) yield return model;
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Get, "tts/v1/voices");
        request.Headers.Authorization = new("Bearer", key);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) yield break; // An STT-only key cannot list TTS voices.
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(body.ValueKind == JsonValueKind.Array ? body : Property(body, "voices")))
        {
            var voice = String(item, "id") ?? String(item, "voice") ?? String(item, "voice_id");
            if (voice is null || !VoiceId.IsMatch(voice) || !seen.Add(voice)) continue;
            yield return new() { Id = $"tts/{voice}", Name = String(item, "label") ?? voice, Type = "speech", OwnedBy = "Moses", Tags = ["voice"], Description = String(item, "language") };
        }
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select a Moses speech model.", 422);
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        var native = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        foreach (var name in new[] { "voice", "response_format", "speed" })
            if (native.TryGetValue(name, out var value)) fields.TryAdd(name, value);
        if (Voice(request.Model) is { } voice) NativeMediaOptions.Set(fields, "voice", voice);
        NativeMediaOptions.Set(fields, "model", "tts");
        fields.Remove("stream_format");
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("tts/v1/audio/speech", fields, NativeHttp.Bearer(RequiredKey(credentials, Id)), headers, Json, "audio/*");
        return await NativeHttp.SendAsync(client, message, ct);
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.TranscribeAsync(RequireTranscription(model), audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 })
            throw new ProviderRequestException("Moses requires one nonempty audio file.");
        return transcriptions.NativeAsync(RequireTranscription(model), request, headers, ct, emulateStreaming: true, bracketArrays: true);
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireTranscription(request.Model);
        return transcriptions.StreamAsync(request, headers, ct, emulateStreaming: true);
    }

    private string RequireTranscription(string model) => IsTranscriptionModel(model) ? model : throw new ProviderRequestException("Select the Moses transcription model.", 422);
}
