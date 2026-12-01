using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

internal sealed partial class CaseDevProvider
{
    private const string DefaultVoice = "EXAVITQu4vr4xnSDxMaL";
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "model_id", "input", "text", "response_format", "stream_format", "stream", "voice", "instructions", "speed", "language" };

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakCoreAsync(request, headers, false, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakCoreAsync(request, headers, true, ct);

    private async Task<HttpResponseMessage> SpeakCoreAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        bool streaming, CancellationToken ct)
    {
        var modelParts = request.Model.Split('/', 2);
        var model = modelParts[0];
        var modelVoice = modelParts.Length == 2 ? modelParts[1] : null;
        if (!IsSpeechModel(request.Model) || modelVoice is not null && string.IsNullOrWhiteSpace(modelVoice))
            throw new ProviderRequestException("Unsupported Case.dev speech model.", 422);
        if (!streaming && model == StreamingOnlyModel)
            throw new ProviderRequestException("This Case.dev model requires streaming speech.", 422);
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Case.dev speech requires input.");

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields);
        var format = (request.ResponseFormat ?? Option(payload, "output_format"))?.Trim().ToLowerInvariant() switch
        {
            null or "" or "mp3" => "mp3_44100_128",
            "pcm" or "pcm16" => "pcm_24000",
            var other => other,
        };
        if (!(format is "mp3_44100_128" or "pcm_16000" or "pcm_22050" or "pcm_24000" or "pcm_44100"
            || format == (streaming ? "mp3_22050_32" : "mp3_44100_192")))
            throw new ProviderRequestException("Unsupported Case.dev speech output format.", 422);

        // A voice qualified model is the route's selected voice. Otherwise prefer the typed voice over native options.
        var voice = modelVoice ?? request.Voice?.Trim() ?? Option(payload, "voice_id") ?? DefaultVoice;
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Case.dev speech requires a nonempty voice ID.");
        SetField(payload, "model_id", model);
        SetField(payload, "voice_id", voice);
        SetField(payload, "output_format", format);
        SetField(payload, "text", request.Input);
        if (request.AdditionalProperties?.GetValueOrDefault("language") is { ValueKind: JsonValueKind.String } language
            && !string.IsNullOrWhiteSpace(language.GetString()))
            SetField(payload, "language_code", language.GetString());

        using var client = CreateClient();
        using var response = await MediaHttp.SendAsync(client, HttpMethod.Post, streaming ? "voice/v1/speak/stream" : "voice/v1/speak",
            Body(payload), "Bearer", ApiKey(), headers, ct);
        var content = response.Content;
        if (content.Headers.ContentLength == 0) throw new IOException("Case.dev returned no speech audio.");
        var metadata = NativeMediaOptions.Metadata(Id, new { audioFormat = format, headers = NativeHttp.SafeResponseMetadataHeaders(response) });
        if (content.Headers.ContentType?.MediaType is null or "application/octet-stream")
            content.Headers.ContentType = new MediaTypeHeaderValue(format.StartsWith("mp3_", StringComparison.Ordinal) ? "audio/mpeg" : "audio/pcm");
        response.Content = null;
        return new SpeechProviderResponse(content, metadata);
    }

    private static string? Option(Dictionary<string, JsonElement> payload, string name)
        => payload.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static void SetField<T>(Dictionary<string, JsonElement> payload, string name, T value)
    {
        foreach (var alias in payload.Keys.Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(alias);
        payload[name] = JsonSerializer.SerializeToElement(value);
    }
}
