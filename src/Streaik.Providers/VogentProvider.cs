using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Core.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VogentProviderRegistration
{
    public static IServiceCollection AddVogent(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VogentProvider.Id, "https://api.vogent.ai/");
        return services.AddProvider<VogentProvider>(VogentProvider.Id);
    }
}

internal sealed class VogentProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "vogent";
    private const string Tts = "tts", Multispeaker = "tts/multispeaker";
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "voice", "response_format", "stream", "stream_format", "instructions", "speed" };

    public bool IsSpeechModel(string model) => model.Equals(Tts, StringComparison.OrdinalIgnoreCase) || VoiceId(model) is not null;
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        yield return SpeechModel(Tts, "Vogent TTS");
        yield return SpeechModel(Multispeaker, "Vogent Multispeaker TTS");

        using var client = clients.CreateClient(Id);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var voices = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "multispeaker" };
        string? cursor = null;
        for (var page = 0; page < 100; page++)
        {
            var path = cursor is null ? "api/voices" : $"api/voices?cursor={Uri.EscapeDataString(cursor)}";
            var body = await NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct);
            var items = Property(body, "voices");
            if (items.ValueKind != JsonValueKind.Array) throw new JsonException("Vogent returned no voice list.");
            foreach (var item in items.EnumerateArray())
                if (String(item, "id")?.Trim() is { } id && ValidVoiceId(id) && voices.Add(id))
                    yield return SpeechModel($"{Tts}/{id}", String(item, "name") ?? id, String(item, "description"), ["voice"]);

            cursor = String(body, "cursor");
            if (string.IsNullOrWhiteSpace(cursor)) yield break;
            if (!cursors.Add(cursor)) throw new JsonException("Vogent returned a repeated voice cursor.");
        }
        throw new JsonException("Vogent voice discovery exceeded the page limit.");
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, headers, ct);

    private async Task<HttpResponseMessage> SendSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select tts, tts/{voiceId}, or tts/multispeaker.");
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Vogent speech requires text input.");
        var key = RequiredKey(credentials, Id);
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields);
        var multispeaker = request.Model.Equals(Multispeaker, StringComparison.OrdinalIgnoreCase);
        var nativeVoice = Text(Take(body, "voiceId"), "voiceId");
        var voice = (multispeaker ? null : VoiceId(request.Model)) ?? request.Voice ?? nativeVoice;
        var lines = Take(body, "lines");
        if (multispeaker)
        {
            if (lines.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Vogent multispeaker requires lines or a voice with text input.");
                lines = JsonSerializer.SerializeToElement(new[] { new { text = request.Input, voiceId = voice.Trim() } }, Json);
            }
            if (lines.ValueKind != JsonValueKind.Array || lines.GetArrayLength() == 0 || lines.EnumerateArray().Any(line =>
                string.IsNullOrWhiteSpace(String(line, "text")) || string.IsNullOrWhiteSpace(String(line, "voiceId"))))
                throw new ProviderRequestException("Each Vogent multispeaker line requires text and voiceId.");
            body["lines"] = lines;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Vogent requires a voice or a tts/{voiceId} model.");
            NativeMediaOptions.Set(body, "voiceId", voice.Trim());
            NativeMediaOptions.Set(body, "text", request.Input);
        }

        var mime = ApplyFormat(body, request.ResponseFormat);
        using var client = clients.CreateClient(Id);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, multispeaker ? "api/tts/multispeaker" : "api/tts")
            { Content = JsonContent.Create(body, options: Json) };
        NativeHttp.Bearer(key)(outbound.Headers);
        outbound.Headers.Accept.ParseAdd(mime);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var content = upstream.Content;
        var actual = content.Headers.ContentType?.MediaType;
        if (content.Headers.ContentLength == 0 || actual is not (null or "application/octet-stream")
            && !actual.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            throw new JsonException("Vogent did not return audio.");
        if (actual is null or "application/octet-stream") content.Headers.ContentType = new(mime);
        var metadata = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(new
            { headers = NativeHttp.SafeResponseMetadataHeaders(upstream) }, Json), key);
        // Transfer the content to the caller without buffering the upstream audio.
        upstream.Content = null;
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, metadata));
    }

    private static string ApplyFormat(Dictionary<string, JsonElement> body, string? requested)
    {
        var raw = Take(body, "format");
        if (raw.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
            throw new ProviderRequestException("Vogent format must be an object.");
        var legacyType = Text(Take(body, "outputType"), "outputType");
        var legacyRate = Take(body, "sampleRate");
        var format = raw.ValueKind == JsonValueKind.Object
            ? raw.EnumerateObject().ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal) : new();
        var output = Text(Property(raw, "outputType"), "format.outputType");
        if (!string.IsNullOrWhiteSpace(requested) || legacyType is not null || legacyRate.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            output = NormalizeOutputType(!string.IsNullOrWhiteSpace(requested) ? requested : legacyType ?? output ?? "WAV_PCM16");
            NativeMediaOptions.Set(format, "outputType", output);
            if (legacyRate.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                if (legacyRate.ValueKind != JsonValueKind.Number || !legacyRate.TryGetInt32(out var rate) || rate <= 0)
                    throw new ProviderRequestException("Vogent sampleRate must be a positive integer.");
                NativeMediaOptions.Set(format, "sampleRate", rate);
            }
            else if (!format.ContainsKey("sampleRate")) NativeMediaOptions.Set(format, "sampleRate", 24000);
            NativeMediaOptions.Set(body, "format", format);
        }
        else if (raw.ValueKind == JsonValueKind.Object) body["format"] = raw;

        return NormalizeOutputType(output ?? "WAV_PCM16") switch
        {
            "WAV_PCM16" => "audio/wav", "RAW_PCM16" => "audio/pcm", "MP3" => "audio/mpeg", _ => "application/octet-stream"
        };
    }

    internal static string? VoiceId(string model)
        => model.StartsWith(Tts + "/", StringComparison.OrdinalIgnoreCase) && ValidVoiceId(model[(Tts.Length + 1)..])
            ? model[(Tts.Length + 1)..] : null;

    private static bool ValidVoiceId(string value) => value.Length is > 0 and <= 256 && !value.Contains('/') && !value.Any(char.IsControl);
    private static string NormalizeOutputType(string type) => type.Trim().ToUpperInvariant() switch
    {
        "WAV" or "WAVE" => "WAV_PCM16", "PCM" or "PCM16" or "RAW" => "RAW_PCM16", var other => other
    };

    private static JsonElement Take(Dictionary<string, JsonElement> body, string name)
    {
        JsonElement value = default;
        foreach (var key in body.Keys.Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
            body.Remove(key, out value);
        return value;
    }

    private static string? Text(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        _ => throw new ProviderRequestException($"Vogent {name} must be a string.")
    };

    private static Model SpeechModel(string id, string name, string? description = null, string[]? tags = null)
        => new() { Id = id, Name = name, Type = "speech", OwnedBy = "Vogent", Description = description, Tags = tags };
}
