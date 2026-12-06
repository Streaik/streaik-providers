using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class ElizaProvider
{
    private static readonly HashSet<string> SpeechControls = Fields("text", "input", "model", "modelId", "model_id", "stream", "stream_format", "response_format");
    private static readonly HashSet<string> TranscriptionControls = Fields("audio", "file", "model", "stream", "response_format", "timestamp_granularities", "timestamp_granularities[]");

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Eliza speech requires text.");
        var options = Read(Id, request.AdditionalProperties, SpeechControls);
        var nativeVoice = Take(options, "voiceId", "voice_id", "voice");
        var voice = request.Voice ?? nativeVoice;
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Eliza speech requires a voice ID.");
        var model = string.IsNullOrWhiteSpace(request.Model) ? DefaultVoiceModel : request.Model;
        var similarity = Take(options, "similarity_boost", "similarityBoost");
        if (similarity is not null)
        {
            if (double.TryParse(similarity, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
                Set(options, "similarity_boost", number);
            else Set(options, "similarity_boost", similarity);
        }
        if (options.TryGetValue("stability", out var stability) && stability.ValueKind == JsonValueKind.String && ReadNumber(stability) is { } parsed)
            Set(options, "stability", parsed);
        Set(options, "text", request.Input);
        Set(options, "voiceId", voice);
        Set(options, "modelId", model);

        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "v1/voice/tts") { Content = JsonContent.Create(options, options: Json) };
        VoiceAuth(ApiKey())(outbound.Headers);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var audio = upstream.Content;
        if (audio.Headers.ContentType?.MediaType is null or "application/octet-stream") audio.Headers.ContentType = new("audio/mpeg");
        if (!audio.Headers.ContentType!.MediaType!.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException("Eliza did not return audio.");
        var result = new SpeechProviderResponse(audio, Metadata(Id, new { endpoint = "v1/voice/tts", modelId = model, voiceId = voice,
            contentType = audio.Headers.ContentType.MediaType, contentLength = audio.Headers.ContentLength,
            headers = NativeHttp.SafeResponseMetadataHeaders(upstream) }));
        upstream.Content = null;
        return result;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var form = new MultipartFormDataContent();
        AddFile(form, "audio", audio, mediaType, fileName);
        foreach (var (name, value) in Read(Id, options, TranscriptionControls))
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        if (!string.IsNullOrWhiteSpace(language) && !form.Any(part => part.Headers.ContentDisposition?.Name?.Trim('"') == "language"))
            form.Add(new StringContent(language), "language");
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "v1/voice/stt") { Content = form };
        VoiceAuth(key)(outbound.Headers);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var root = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var safe = SafeResult(root, key);
        return new()
        {
            Text = String(root, "transcript") ?? String(root, "text") ?? "", Language = String(root, "language"),
            DurationInSeconds = (ReadNumber(Property(root, "duration_ms")) ?? ReadNumber(Property(root, "durationMs"))) / 1000
                ?? ReadNumber(Property(root, "duration")) ?? ReadNumber(Property(root, "duration_seconds")) ?? ReadNumber(Property(root, "durationInSeconds")),
            ProviderMetadata = new() { [Id] = safe },
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Body = safe, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) }
        };
    }

    private static double? ReadNumber(JsonElement value) =>
        (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            || value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
        && double.IsFinite(number) ? number : null;

    private static string? Take(Dictionary<string, JsonElement> options, params string[] names)
    {
        string? result = null;
        foreach (var name in names)
            foreach (var key in options.Keys.Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                var value = options[key];
                options.Remove(key);
                if (result is null && value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    result = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
            }
        return result;
    }
}
