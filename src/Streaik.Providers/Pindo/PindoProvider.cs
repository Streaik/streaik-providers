using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PindoRegistration
{
    public static IServiceCollection AddPindo(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PindoProvider.Id, "https://api.pindo.io/ai/");
        PublicMediaDelivery.AddClient(services, PindoProvider.Assets);
        return services.AddProvider<PindoProvider>(PindoProvider.Id);
    }
}

internal sealed class PindoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "pindo";
    internal const string Assets = "pindo-assets";
    private const int AudioLimit = 25 * 1024 * 1024;

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public bool IsSpeechModel(string model) => model == "tts/rw";
    public bool IsTranscriptionModel(string model) => model is "stt/rw" or "stt/sw" or "stt/lg";

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Pindo transcription requires stt/rw, stt/sw or stt/lg.", 422);
        var fields = MediaJobs.FileOptions(Id, audio, options, "lang");
        var lang = model[4..];
        ValidateLanguage(fields, lang, language);
        using var form = new MultipartFormDataContent();
        AddFile(form, "audio", audio, mediaType, fileName);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, model, form, "Bearer", key, headers, ct);
        var raw = await ReadResult(response, "stt", ct);
        var safe = NativeMediaOptions.SafeResult(raw, key, String(Property(raw, "data"), "uploaded_audio_url"));
        var text = String(Property(safe, "data"), "text") ?? throw new JsonException("Missing Pindo transcript.");
        var result = HttpSpeechMedia.Transcript(Id, safe, text, lang, null, [], response);
        result.Usage = NativeUsage(safe);
        return result;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input) || request.StreamFormat is not (null or "audio")
            || request.ResponseFormat is not (null or "wav" or "audio/wav") || request.Instructions is not null || request.Voice is not null)
            throw new ProviderRequestException("Pindo speech requires tts/rw, text input and WAV output without voice selection or instructions.", 422);
        var fields = MediaJobs.Options(Id, request.AdditionalProperties, "lang", "language", "speech_rate", "audio");
        ValidateLanguage(fields, "rw");
        if (fields.ContainsKey("audio")) throw new ProviderRequestException("Pindo sample audio has no documented JSON encoding.", 422);
        var rate = request.Speed ?? 1.0;
        if ((fields.TryGetValue("speech_rate", out var value) && (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out rate)))
            || !double.IsFinite(rate) || rate is < 0.5 or > 2.0)
            throw new ProviderRequestException("Pindo speech_rate must be between 0.5 and 2.0.", 422);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, request.Model,
            JsonContent.Create(new { text = request.Input, lang = "rw", speech_rate = rate }), "Bearer", key, headers, ct);
        var raw = await ReadResult(response, "tts", ct);
        if (String(Property(raw, "data"), "generated_audio_url") is not { Length: > 0 } url || url.Contains(key, StringComparison.Ordinal))
            throw new JsonException("Missing or invalid Pindo generated audio URL.");

        // The returned URL is the only delivery contract. Never resolve a path against the authenticated API.
        using var assets = clients.CreateClient(Assets);
        var (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, url, "audio/wav", AudioLimit, ct);
        var safe = NativeMediaOptions.SafeResult(raw, key, url);
        return MediaJobs.Speech(Id, bytes, mime, safe, NativeUsage(safe));
    }

    private static void ValidateLanguage(Dictionary<string, JsonElement> fields, string expected, string? language = null)
    {
        if ((!string.IsNullOrEmpty(language) && language != expected) || fields.Any(pair =>
            pair.Key is "language" or "lang" && (pair.Value.ValueKind != JsonValueKind.String || pair.Value.GetString() != expected)))
            throw new ProviderRequestException($"The selected Pindo model requires language '{expected}'.", 422);
    }

    private static async Task<JsonElement> ReadResult(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (String(raw, "status") != "success" || String(raw, "object") != operation || Property(raw, "error").ValueKind != JsonValueKind.Null
            || Property(raw, "code") is not { ValueKind: JsonValueKind.Number } code || !code.TryGetInt32(out var status) || status != 200)
            throw new JsonException($"Pindo returned an unsuccessful or malformed {operation} response.");
        return raw;
    }
}
