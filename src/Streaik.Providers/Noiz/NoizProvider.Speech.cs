using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Noiz;

internal sealed partial class NoizProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "input", "text", "prompt", "voice", "instructions", "response_format", "stream_format", "stream", "file",
        "voice_id", "output_format", "target_lang", "language", "speed", "filter_type", "quality_preset", "duration",
        "similarity_enh", "emo", "trim_silence", "save_voice"
    };
    private static readonly Dictionary<string, string[]> GuestVoices = new(StringComparer.Ordinal)
    {
        ["en"] = ["95814add", "5a68d66b", "a845c7de", "883b6b7c", "0e4ab6ec"],
        ["zh"] = ["3b9f1e27", "b4775100", "ac09aeb4", "87cb2405", "77e15f2c"],
        ["ja"] = ["063a4491", "4252b9c8", "578b4be2", "f00e45a1", "a9249ce7"]
    };

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown Noiz speech model.", 404);
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Noiz requires text input.");

        var sound = request.Model.Equals(Sound, StringComparison.OrdinalIgnoreCase);
        var guest = request.Model.Equals(Guest, StringComparison.OrdinalIgnoreCase);
        var fields = new Dictionary<string, JsonElement>(Read(Id, request.AdditionalProperties, SpeechControls), StringComparer.OrdinalIgnoreCase);
        var voiceAlias = VoiceFromModel(request.Model);
        var nativeVoice = Text(fields, "voice_id");
        var voice = voiceAlias ?? request.Voice ?? nativeVoice;
        var language = Text(fields, "language") ?? Text(fields, "target_lang");
        fields.Remove("language");
        var speed = request.Speed ?? Number(fields, "speed");
        var format = (request.ResponseFormat ?? Text(fields, "output_format"))?.Trim().ToLowerInvariant();
        format = format switch { "wave" => "wav", "mpeg" => "mp3", "" => null, _ => format };
        if ((guest || sound) && format is not (null or "wav" or "mp3")) throw new ProviderRequestException("Noiz guest speech and sound support wav or mp3.");
        if (guest)
        {
            if (request.Input.Length > 400) throw new ProviderRequestException("Noiz guest speech accepts up to 400 characters.");
            if (language is not null && !GuestVoices.ContainsKey(language)) throw new ProviderRequestException("Noiz guest speech supports en, zh, or ja.");
            var voices = language is null ? GuestVoices.Values.SelectMany(values => values) : GuestVoices[language];
            if (!string.IsNullOrWhiteSpace(voice) && !voices.Contains(voice, StringComparer.OrdinalIgnoreCase))
                throw new ProviderRequestException("Noiz guest voice is not available for the selected language.");
            if (speed is < 0.5 or > 2 || Text(fields, "filter_type") is not (null or "telephone" or "radio" or "hall" or "studio"))
                throw new ProviderRequestException("Invalid guest speech speed or filter.");
        }
        if (sound && (request.Input.Length > 500 || Number(fields, "duration") is < 1 or > 30))
            throw new ProviderRequestException("Noiz sound accepts up to 500 characters and a duration of 1–30 seconds.");
        if (!guest && !sound && request.Input.Length > 5000)
            throw new ProviderRequestException("Noiz text-to-speech accepts up to 5000 characters.");
        if (speed is { } rate && !double.IsFinite(rate)) throw new ProviderRequestException("Invalid Noiz speed.");

        Set(fields, sound ? "prompt" : "text", request.Input);
        if (format is not null) Set(fields, "output_format", format);
        else fields.Remove("output_format");
        if (!sound)
        {
            if (!string.IsNullOrWhiteSpace(voice)) Set(fields, "voice_id", voice.Trim());
            else fields.Remove("voice_id");
            if (language is not null) Set(fields, "target_lang", language);
            if (speed is not null) Set(fields, "speed", speed);
        }
        else
        {
            fields.Remove("voice_id");
            fields.Remove("target_lang");
            fields.Remove("speed");
        }

        using var client = clients.CreateClient(Id);
        using var form = new MultipartFormDataContent();
        AddNativeFields(form, fields);
        var key = guest ? null : RequiredKey(credentials, Id);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, guest ? "guest/text-to-speech" : sound ? Sound : Speech) { Content = form };
        Authorize(outbound.Headers, key);
        if (!guest) NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var mime = upstream.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() switch
        {
            "audio/x-wav" or "audio/wave" => "audio/wav", "audio/mp3" => "audio/mpeg",
            null or "application/octet-stream" => format == "mp3" ? "audio/mpeg" : "audio/wav",
            { } audio when audio.StartsWith("audio/", StringComparison.Ordinal) => audio,
            _ => throw new JsonException("Noiz did not return audio.")
        };
        await upstream.Content.LoadIntoBufferAsync(32 * 1024 * 1024, ct);
        var bytes = await upstream.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length == 0) throw new JsonException("Noiz returned empty audio.");

        var generation = upstream.Headers.TryGetValues("X-Gen-Product-Id", out var values) ? values.FirstOrDefault() : null;
        if (sound && ValidSegment(generation))
        {
            // Delete only the generation explicitly identified by this response, not any user-supplied history ID.
            using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cleanup.CancelAfter(TimeSpan.FromSeconds(5));
            using var delete = new HttpRequestMessage(HttpMethod.Delete, "text-to-sound-history/" + Uri.EscapeDataString(generation!));
            Authorize(delete.Headers, key);
            try { using var unused = await NativeHttp.SendAsync(client, delete, cleanup.Token); }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        var audioContent = new ByteArrayContent(bytes);
        audioContent.Headers.ContentType = new(mime);
        var metadata = JsonSerializer.SerializeToElement(new { headers = NativeHttp.SafeResponseMetadataHeaders(upstream), generation_id = generation }, Json);
        return new SpeechProviderResponse(audioContent, Metadata(Id, key is null ? metadata : SafeResult(metadata, key)));
    }

    private static string? Text(Dictionary<string, JsonElement> fields, string name) => fields.GetValueOrDefault(name) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        _ => throw new ProviderRequestException($"Noiz '{name}' must be a string.")
    };

    private static double? Number(Dictionary<string, JsonElement> fields, string name) => fields.GetValueOrDefault(name) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out var number) && double.IsFinite(number) => number,
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        _ => throw new ProviderRequestException($"Noiz '{name}' must be a number.")
    };
}
