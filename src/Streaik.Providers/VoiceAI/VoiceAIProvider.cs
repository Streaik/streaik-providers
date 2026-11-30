using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VoiceAIProviderRegistration
{
    public static IServiceCollection AddVoiceAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VoiceAIProvider.Id, "https://dev.voice.ai/api/v1/tts/");
        return services.AddProvider<VoiceAIProvider>(VoiceAIProvider.Id);
    }
}

internal sealed class VoiceAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "voiceai";
    private static readonly string[] Models = ["voiceai-tts-v1-latest", "voiceai-tts-v1-2026-02-10",
        "voiceai-tts-multilingual-v1-latest", "voiceai-tts-multilingual-v1-2026-02-10"];
    private static readonly string[] Languages = ["en", "ca", "sv", "es", "fr", "de", "it", "pt", "pl", "ru", "nl"];
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "voice", "response_format", "stream_format", "stream", "instructions" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        foreach (var model in Models) yield return Entry(model, model);
        using var client = clients.CreateClient(Id);
        var voices = await JsonAsync<JsonElement>(client, HttpMethod.Get, "voices", null, "Bearer", key,
            new Dictionary<string, string>(), ct);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var voice in Array(voices))
        {
            var voiceId = (Field(voice, "voice_id") ?? Field(voice, "voiceId") ?? Field(voice, "id"))?.Trim();
            if (string.IsNullOrWhiteSpace(voiceId) || voiceId.Contains('/') ||
                !string.Equals(Field(voice, "status")?.Trim(), "AVAILABLE", StringComparison.OrdinalIgnoreCase) || !seen.Add(voiceId)) continue;
            foreach (var model in Models)
            foreach (var language in Languages)
                yield return Entry($"{model}/{voiceId}/{language}", $"{model}, {Field(voice, "name")?.Trim() ?? voiceId} {language.ToUpperInvariant()}", ["voice"]);
        }
    }

    public bool IsSpeechModel(string model)
    {
        var parts = model.Split('/');
        return parts.Length is 1 or 3 && parts.All(part => !string.IsNullOrWhiteSpace(part)) && Models.Contains(parts[0], StringComparer.OrdinalIgnoreCase);
    }

    public bool IsTranscriptionModel(string model) => false;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Expected a VoiceAI model or model/voiceId/language.", 422);
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("VoiceAI requires nonempty text.");
        var parts = request.Model.Split('/');
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        var nativeVoice = ReadText("voice_id");
        var nativeLanguage = ReadText("language");
        var nativeFormat = ReadText("audio_format");
        NormalizeNumber("temperature");
        NormalizeNumber("top_p");
        var voice = (parts.Length == 3 ? parts[1] : request.Voice ?? nativeVoice)?.Trim();
        var language = (parts.Length == 3 ? parts[2] : nativeLanguage)?.Trim().ToLowerInvariant();
        var format = (request.ResponseFormat ?? nativeFormat)?.Trim().ToLowerInvariant() switch
        { null or "" or "mpeg" => "mp3", "wave" => "wav", var name => name };
        var body = new JsonObject();
        foreach (var (name, value) in options) body[name] = Copy(value);
        body["model"] = Models.First(model => model.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
        body["text"] = request.Input;
        body["audio_format"] = format;
        if (!string.IsNullOrWhiteSpace(voice)) body["voice_id"] = voice;
        if (!string.IsNullOrWhiteSpace(language)) body["language"] = language;

        using var client = clients.CreateClient(Id);
        using var upstream = await SendAsync(client, HttpMethod.Post, "speech", JsonContent.Create(body), "Bearer", RequiredKey(credentials, Id), headers, ct);
        var audio = upstream.Content;
        var mime = audio.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream")
            audio.Headers.ContentType = new(format switch
            {
                "wav" => "audio/wav", "opus" or "ogg" => "audio/ogg", "aac" => "audio/aac", "flac" => "audio/flac",
                "pcm" or "pcm16" => "application/octet-stream", _ => "audio/mpeg"
            });
        else if (!mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new IOException("VoiceAI did not return audio.");
        if (audio.Headers.ContentLength == 0) throw new IOException("VoiceAI returned empty audio.");
        var warnings = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
        if (parts.Length == 3)
        {
            Ignored("voice", request.Voice, voice);
            Ignored("providerOptions.voiceai.voice_id", nativeVoice, voice);
            Ignored("language", nativeLanguage, language);
        }
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream.Headers.Concat(audio.Headers)
            .GroupBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (string?)string.Join(", ", group.SelectMany(header => header.Value)), StringComparer.OrdinalIgnoreCase));
        var response = new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new { headers = responseHeaders, warnings }));
        upstream.Content = null;
        return response;

        void Ignored(string feature, string? supplied, string? effective)
        {
            if (!string.IsNullOrWhiteSpace(supplied) && !string.Equals(supplied.Trim(), effective, StringComparison.OrdinalIgnoreCase))
                warnings.Add(new { type = "ignored", feature, reason = "Derived from the model ID." });
        }

        JsonElement Take(string name)
        {
            var value = default(JsonElement);
            foreach (var key in options.Keys.Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
                options.Remove(key, out value);
            return value;
        }

        string? ReadText(string name) => Take(name) switch
        {
            { ValueKind: JsonValueKind.String } value => value.GetString(),
            { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
            _ => throw new ProviderRequestException($"VoiceAI '{name}' must be a string.")
        };

        void NormalizeNumber(string name)
        {
            var value = Take(name);
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return;
            if (value.ValueKind != JsonValueKind.Number) throw new ProviderRequestException($"VoiceAI '{name}' must be a number.");
            options[name] = value;
        }
    }

    private static Model Entry(string id, string name, string[]? tags = null)
        => new() { Id = id, Name = name, Type = "speech", OwnedBy = Id, Tags = tags };

    private static string? Field(JsonElement item, string name)
        => item.ValueKind != JsonValueKind.Object ? null : item.EnumerateObject()
            .FirstOrDefault(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value switch
            { { ValueKind: JsonValueKind.String } value => value.GetString(), { ValueKind: JsonValueKind.Number } value => value.GetRawText(), _ => null };
}
