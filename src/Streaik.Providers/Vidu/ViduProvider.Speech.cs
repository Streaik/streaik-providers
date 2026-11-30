using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ViduProvider
{
    private static readonly HashSet<string> SpeechReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "prompt", "voice", "speed", "language", "instructions", "stream", "stream_format", "response_format" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unsupported Vidu audio model.", 422);
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Vidu requires nonempty audio input text.");
        var body = Payload(NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechReserved));
        var warnings = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(Unsupported("instructions"));
        if (!string.IsNullOrWhiteSpace(request.ResponseFormat)) warnings.Add(Unsupported("outputFormat"));
        JsonElement raw;
        string url;
        if (request.Model.Equals("audio1.0", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(request.Voice)) warnings.Add(Unsupported("voice"));
            if (request.Speed is not null) warnings.Add(Unsupported("speed"));
            CheckNumber(body, "duration", 2, 10);
            CheckNumber(body, "seed", int.MinValue, int.MaxValue, integer: true);
            body["model"] = "audio1.0";
            body["prompt"] = request.Input;
            raw = await RunTaskAsync("text2audio", body, headers, ct);
            url = FirstCreation(raw);
        }
        else
        {
            var voice = (request.Voice ?? ReadText(body, "voice_setting_voice_id"))?.Trim();
            if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Vidu text-to-speech requires a voice or voice_setting_voice_id.");
            Set(body, "voice_setting_voice_id", voice);
            if (request.Speed is { } speed) Set(body, "voice_setting_speed", speed);
            CheckNumber(body, "voice_setting_speed", 0.5, 2);
            CheckNumber(body, "voice_setting_volume", 0, 10, integer: true);
            CheckNumber(body, "voice_setting_pitch", -12, 12, integer: true);
            body["text"] = request.Input;
            raw = await SendJsonAsync(HttpMethod.Post, "audio-tts", body, headers, ct);
            if (State(raw) != "success") throw new ProviderRequestException("Vidu speech did not complete successfully.", 502);
            url = String(raw, "file_url") ?? throw new JsonException("Vidu did not return a speech URL.");
        }
        var (data, mime) = await DownloadAsync(url, "audio/mpeg", InlineLimit, ct);
        var audio = new ByteArrayContent(Convert.FromBase64String(data));
        audio.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new { body = raw, warnings }));
    }

    private static JsonNode? Find(JsonObject body, string name)
        => body.LastOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private static string? ReadText(JsonObject body, string name) => Find(body, name) switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => throw new ProviderRequestException($"Vidu '{name}' must be a string.")
    };

    private static void CheckNumber(JsonObject body, string name, double min, double max, bool integer = false)
    {
        var node = Find(body, name);
        if (node is null) return;
        if (node is not JsonValue value || !value.TryGetValue<double>(out var number) || !double.IsFinite(number)
            || number < min || number > max || integer && number != Math.Truncate(number))
            throw new ProviderRequestException($"Invalid Vidu '{name}'.", 422);
        if (!body.TryGetPropertyValue(name, out var canonical) || !ReferenceEquals(canonical, node)
            || body.Count(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) > 1)
            Set(body, name, node.DeepClone());
    }
}
