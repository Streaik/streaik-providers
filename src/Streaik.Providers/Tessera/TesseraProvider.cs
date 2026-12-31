using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Catalog;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class TesseraRegistration
{
    public static IServiceCollection AddTessera(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TesseraProvider.Id, "https://api.tesseraai.cloud/v1/");
        return services.AddProvider<TesseraProvider>(TesseraProvider.Id);
    }
}

internal sealed class TesseraProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleInferenceProvider(clients, credentials, Id)
{
    internal const string Id = "tessera";
    private const string Canary = "nvidia/canary-1b-v2", Parakeet = "nvidia/parakeet-tdt-0.6b-v3";
    // Use the same case-sensitive catalog as the generic voice picker, not a second list or an invented voices endpoint.
    private static readonly Dictionary<string, string[]> Voices = new[] { "qwen3-tts", "kokoro-82m" }.ToDictionary(model => model,
        model => ProviderCatalog.ReadModelForm(Id, "speech", model)?["properties"]?["voice"]?["enum"]?.Deserialize<string[]>()
            ?? throw new InvalidOperationException($"Missing Tessera voices for {model}."));

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct))
        {
            var parent = model.Id;
            yield return model;
            if (!Voices.TryGetValue(parent, out var voices)) continue;
            foreach (var voice in voices)
                yield return new() { Id = $"{parent}/{voice}", Type = "speech", Name = $"{model.Name} · {voice}", OwnedBy = "Tessera", Tags = ["voice"] };
        }
    }
    public override bool IsTranscriptionModel(string model) => model is Canary or Parakeet or "whisper-large-v3" or "whisper-large-v3-turbo";
    public override bool IsSpeechModel(string model) => model.Split('/', 2) switch
    {
        [var parent] => Voices.ContainsKey(parent),
        [var parent, var voice] => Voices.TryGetValue(parent, out var voices) && voices.Contains(voice),
        _ => false
    };
    protected override bool LocalTopN => true;

    // The upstream owns case-sensitive voice validation, defaults, alias mapping and Kokoro mixing.
    public override Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown Tessera speech model.");
        if (request.Model.Split('/', 2) is [var parent, var voice])
        {
            request.Model = parent;
            request.Voice = voice;
        }
        if (request.Model == "qwen3-tts" && request.ResponseFormat == "aac")
            throw new ProviderRequestException("Only Kokoro supports AAC.");
        return base.SpeakAsync(request, headers, ct);
    }

    private readonly CompatibleTranscriptionEndpoints canary = Endpoint(clients, credentials, requireLanguage: true);
    private readonly CompatibleTranscriptionEndpoints parakeet = Endpoint(clients, credentials);
    private readonly CompatibleTranscriptionEndpoints whisper = Endpoint(clients, credentials, partialDiarization: true);

    private CompatibleTranscriptionEndpoints Audio(string model, long? size) => model switch
    {
        Canary => canary,
        Parakeet => parakeet,
        "whisper-large-v3" or "whisper-large-v3-turbo" => size > 25 * 1024 * 1024
            ? throw new ProviderRequestException("Whisper accepts up to 25 MB.", 413) : whisper,
        _ => throw new ProviderRequestException("Unknown Tessera transcription model.")
    };

    private static CompatibleTranscriptionEndpoints Endpoint(IHttpClientFactory clients, IProviderCredentials credentials,
        bool requireLanguage = false, bool partialDiarization = false)
        => new(clients, credentials, Id, path: "audio/transcriptions", includeResponseMetadata: true,
            sanitizeResponseMetadata: true, legacyMetadata: true, bracketBatchArrays: true, prepareFields: fields =>
            {
                if (requireLanguage && string.IsNullOrWhiteSpace(fields.GetValueOrDefault("language").ToString()))
                    throw new ProviderRequestException("Canary requires a language.");
                var format = fields.GetValueOrDefault("response_format").ToString();
                if (partialDiarization && format == "diarized_json") throw new ProviderRequestException("Whisper supports diarize but not diarized_json.");
                if (fields.ContainsKey("timestamp_granularities") || fields.ContainsKey("timestamp_granularities[]"))
                {
                    if (format is not ("" or "verbose_json")) throw new ProviderRequestException("Timestamps require verbose_json.");
                    NativeMediaOptions.Set(fields, "response_format", "verbose_json");
                    if (fields.Remove("timestamp_granularities", out var granularities)) fields.TryAdd("timestamp_granularities[]", granularities);
                }
            });

    public override Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Audio(model, request.Files.GetFile("file")?.Length).NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public override async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await Audio(model, audio.CanSeek ? audio.Length : null).TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        // Even text, SRT and VTT are JSON envelopes. Retain the original speaker labels in native metadata.
        if (result.Response.Body is JsonElement raw)
        {
            result.Usage = NativeUsage(raw);
            if (Property(raw, "words").ValueKind == JsonValueKind.Array) result.Words = HttpFileTranscription.Timings(raw, "words", "word").ToArray();
        }
        return result;
    }
}
