using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class UVoiceAIProviderRegistration
{
    public static IServiceCollection AddUVoiceAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, UVoiceAIProvider.Id, "https://api.uvoice.ai/");
        ProviderServiceCollectionExtensions.AddClient(services, UVoiceAIProvider.PublicClient, "https://uvoice.app/");
        return services.AddProvider<UVoiceAIProvider>(UVoiceAIProvider.Id);
    }
}

internal sealed class UVoiceAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "uvoiceai";
    internal const string PublicClient = "uvoiceai-public";
    private const string VoicePrefix = "tts/";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "voice", "voiceID", "voice_id", "response_format", "stream_format", "instructions", "language", "settings" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        using var client = clients.CreateClient(PublicClient);
        var root = await NativeHttp.GetAsync<JsonElement>(client, "?getVoice=true&filter=All&source=API-DOCS", _ => { }, ct);
        var voices = root.ValueKind == JsonValueKind.Array ? root
            : new[] { "data", "items", "voices", "results" }.Select(name => Field(root, name)).FirstOrDefault(value => value.ValueKind == JsonValueKind.Array);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var voice in Array(voices))
        {
            var id = VoiceId(voice);
            if (id is null) continue;
            var display = Text(voice, "displayName") ?? Text(voice, "name");
            var language = Text(voice, "langCode") ?? Text(voice, "lang");
            var gender = Text(voice, "gender")?.ToLowerInvariant();
            var locales = Array(Field(voice, "supportedLangs")).Where(locale => locale.ValueKind == JsonValueKind.Object).ToArray();
            if (locales.Length == 0) locales = [default];
            foreach (var locale in locales)
            {
                ct.ThrowIfCancellationRequested();
                var nativeId = VoiceId(locale) ?? id;
                if (!seen.Add(nativeId)) continue;
                var name = Text(locale, "displayName") ?? display ?? nativeId;
                var code = Text(locale, "langID") ?? Text(locale, "langCode") ?? language;
                yield return new Model { Id = $"{VoicePrefix}{nativeId}", OwnedBy = "UVoiceAI", Type = "speech",
                    Name = code is null ? name : $"{name} ({code.ToUpperInvariant()})", Description = $"UVoiceAI TTS voice {nativeId}.",
                    Tags = new[] { "voice", code, gender }.OfType<string>().ToArray() };
            }
        }
    }

    public bool IsSpeechModel(string model) => true;
    public bool IsTranscriptionModel(string model) => false;

    internal static string ModelVoice(string model)
        => (model.StartsWith(VoicePrefix, StringComparison.OrdinalIgnoreCase) ? model[VoicePrefix.Length..] : model).Trim();

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var voice = ModelVoice(request.Model);
        if (voice.Length == 0) throw new ProviderRequestException("UVoiceAI requires a model with a voice ID.");
        if (request.Input?.Trim().Length is not >= 5) throw new ProviderRequestException("UVoiceAI text must be at least 5 characters.");
        var settings = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        JsonElement Option(string name) => settings.LastOrDefault(field => field.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        string? StringOption(string name) => Option(name) switch
        {
            { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
            { ValueKind: JsonValueKind.String } value => value.GetString(),
            _ => throw new ProviderRequestException($"UVoiceAI {name} must be a string.")
        };
        var requestedFormat = request.ResponseFormat ?? StringOption("outputFormat");
        var format = string.IsNullOrWhiteSpace(requestedFormat) ? "wav" : SpeechWire.Format(requestedFormat);
        if (format == "wave") format = "wav";
        if (format is not ("wav" or "mp3")) throw new ProviderRequestException("UVoiceAI output format must be wav or mp3.");
        var outputType = string.Equals(StringOption("outputType")?.Trim(), "url", StringComparison.OrdinalIgnoreCase) ? "url" : "binary";
        NativeMediaOptions.Set(settings, "voiceID", voice);
        NativeMediaOptions.Set(settings, "text", request.Input);
        NativeMediaOptions.Set(settings, "outputFormat", format);
        NativeMediaOptions.Set(settings, "outputType", outputType);
        foreach (var name in new[] { "speed", "volume", "pitch", "key", "autoBreak" })
        {
            var value = Option(name);
            if (name == "speed" && request.Speed is { } speed) value = JsonSerializer.SerializeToElement(speed, Json);
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
            var valid = name switch
            {
                "autoBreak" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "key" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var shift) && shift is >= -6 and <= 6,
                _ => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var ratio) && ratio is >= 0.5 and <= 1.5
            };
            if (!valid) throw new ProviderRequestException($"Invalid UVoiceAI {name} option.");
            NativeMediaOptions.Set(settings, name, value);
        }

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var upstream = await SendAsync(client, HttpMethod.Post, "generate", JsonContent.Create(new { settings }, options: Json), "Bearer", key, headers, ct);
        var upstreamHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        if (outputType == "url" || upstream.Content.Headers.ContentType?.MediaType is { } type && type.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            var response = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
            var url = response.ValueKind == JsonValueKind.String ? response.GetString()
                : new[] { "url", "audioUrl", "audio_url", "file", "fileUrl", "file_url", "result" }.Select(name => Text(response, name)).FirstOrDefault(value => value is not null);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !TrustedAsset(uri))
                throw new IOException("UVoiceAI did not return a trusted audio URL.");
            using var assets = clients.CreateClient(PublicClient);
            using var download = new HttpRequestMessage(HttpMethod.Get, uri);
            // Delivery URLs may be signed. Never attach API credentials or surface the URL in download errors.
            using var asset = await assets.SendAsync(download, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!asset.IsSuccessStatusCode) throw new IOException("UVoiceAI audio download failed.");
            return Wrap(asset, format, upstreamHeaders, NativeMediaOptions.SafeResult(response, key, url));
        }
        return Wrap(upstream, format, upstreamHeaders, null);
    }

    private static bool TrustedAsset(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
            // These delivery locations are listed in the provider's API documentation.
            && (uri.IdnHost == "cdn.uvoice.app" || uri.IdnHost == "hearme.blob.core.windows.net"
                && uri.AbsolutePath.StartsWith("/audiostorage/", StringComparison.Ordinal));

    private static SpeechProviderResponse Wrap(HttpResponseMessage response, string format, IReadOnlyDictionary<string, string> headers, JsonElement? body)
    {
        var audio = response.Content;
        var mime = audio.Headers.ContentType?.MediaType?.ToLowerInvariant();
        (format, mime) = mime switch
        {
            "audio/wav" or "audio/x-wav" or "audio/wave" => ("wav", "audio/wav"),
            "audio/mpeg" or "audio/mp3" => ("mp3", "audio/mpeg"),
            null or "application/octet-stream" => (format, format == "wav" ? "audio/wav" : "audio/mpeg"),
            _ => throw new IOException("UVoiceAI did not return WAV or MP3 audio.")
        };
        if (audio.Headers.ContentLength == 0) throw new IOException("UVoiceAI did not return audio.");
        audio.Headers.ContentType = new(mime);
        var result = new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new { audioFormat = format, headers, response = body }));
        response.Content = null;
        return result;
    }

    private static string? VoiceId(JsonElement voice) => Text(voice, "voiceID") ?? Text(voice, "voice_id");

    private static string? Text(JsonElement source, string name) => Field(source, name) switch
    {
        { ValueKind: JsonValueKind.String } value when value.GetString()?.Trim() is { Length: > 0 } text => text,
        { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
        _ => null
    };

    private static JsonElement Field(JsonElement source, string name) => source.ValueKind == JsonValueKind.Object
        ? source.EnumerateObject().FirstOrDefault(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value : default;
}
