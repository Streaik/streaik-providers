using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AudioPodAI;

internal sealed partial class AudioPodAIProvider
{
    private const int SpeechLimit = 64 * 1024 * 1024;
    private const int SidecarLimit = 8 * 1024 * 1024;

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var speech = request.Deserialize<AudioSpeechRequest>(Json) ?? throw new ProviderRequestException("Invalid speech request.");
        speech.Model = model;
        return SpeakAsync(speech, headers, ct);
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select an AudioPod speech model.", 422);
        if (request.StreamFormat is not (null or "audio")) throw new ProviderRequestException("AudioPod speech returns completed HTTP audio.", 422);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 20_000)
            throw new ProviderRequestException("AudioPod speech requires 1–20,000 characters.");

        var body = JsonSerializer.SerializeToElement(HttpSpeechMedia.SpeechPayload(Id, request), Json);
        var split = request.Model.Split('/', 2);
        var selectedEngine = split[0] == VoiceDefault ? null : split[0];
        var requestedEngine = OptionalString(body, "engine");
        if (selectedEngine is not null && requestedEngine is not null && selectedEngine != requestedEngine)
            throw new ProviderRequestException("The selected AudioPod model and engine disagree.", 422);
        var engine = requestedEngine ?? selectedEngine;
        var requestedVoice = OptionalString(body, "voice") ?? OptionalString(body, "voice_id");
        // A catalog voice is already selected by the model. The voice field is used by engine-only models.
        var voice = split.Length == 2 ? split[1] : requestedVoice;
        if (!ValidSegment(voice) || engine is not null && !ValidSegment(engine))
            throw new ProviderRequestException("Select a valid AudioPod voice and engine.");

        var format = OptionalString(body, "audio_format") ?? OptionalString(body, "response_format") ?? "mp3";
        var mime = format switch
        {
            "mp3" => "audio/mpeg", "wav" => "audio/wav", "ogg" => "audio/ogg",
            _ => throw new ProviderRequestException("AudioPod supports MP3, WAV, or OGG speech output.", 422)
        };
        var fields = new Dictionary<string, string> { ["input_text"] = request.Input, ["audio_format"] = format };
        if (engine is not null) fields["engine"] = engine;
        if (Property(body, "speed") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } speed)
        {
            if (speed.ValueKind != JsonValueKind.Number || !speed.TryGetDouble(out var value) || value is < 0.25 or > 4 || !double.IsFinite(value))
                throw new ProviderRequestException("AudioPod speed must be between 0.25 and 4.");
            fields["speed"] = speed.GetRawText();
        }
        if (engine is not ("gemini_tts" or "openai_tts") && OptionalString(body, "language") is { } language) fields["language"] = language;
        if (OptionalString(body, "style", 500) is { } style) fields["style"] = style;
        if (OptionalString(body, "instructions", 1_000) is { } instructions) fields["instructions"] = instructions;

        if (Property(body, "generation_params") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } generation)
        {
            if (generation.ValueKind == JsonValueKind.String)
            {
                try { generation = JsonSerializer.Deserialize<JsonElement>(generation.GetString()!, Json); }
                catch (JsonException) { throw new ProviderRequestException("AudioPod generation_params must be a JSON object."); }
            }
            if (generation.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("AudioPod generation_params must be a JSON object.");
            fields["generation_params"] = generation.GetRawText();
        }
        return WithinJobBudgetAsync(token => GenerateAsync(voice!, mime, fields, token), ct);
    }

    private async Task<HttpResponseMessage> GenerateAsync(string identifier, string mime, Dictionary<string, string> fields, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        string? voiceId = null;
        await foreach (var voice in VoicesAsync(client, key, ct))
        {
            if (new[] { voice.Id, Value(voice.Body, "uuid"), Value(voice.Body, "voice_id"), Value(voice.Body, "id") }.Contains(identifier, StringComparer.Ordinal))
            {
                voiceId = voice.Id;
                break;
            }
            if (String(voice.Body, "name") == identifier || String(voice.Body, "display_name") == identifier)
                voiceId ??= voice.Id;
        }
        if (voiceId is null) throw new ProviderRequestException("AudioPod voice not found in the accessible voice catalog.", 404);

        using var form = new FormUrlEncodedContent(fields);
        using var started = await SubmitAsync(client, key, $"voice/voices/{Uri.EscapeDataString(voiceId)}/generate", form, ct);
        var (result, _) = await WaitAsync(client, started, key, "voice/tts-jobs/", "/status", TimeSpan.FromSeconds(2), ct);
        var url = String(result.Body, "output_url") ?? throw new JsonException("AudioPod returned no speech asset.");
        using var assets = clients.CreateClient(Assets);
        var (bytes, actualMime) = await PublicMediaDelivery.DownloadBytesAsync(assets, url, mime, SpeechLimit, ct);
        if (bytes.Count == 0) throw new JsonException("AudioPod returned empty speech audio.");

        JsonElement? timestamps = null;
        if (String(result.Body, "timestamps_url") is { Length: > 0 } sidecar)
        {
            var (data, _) = await PublicMediaDelivery.DownloadBytesAsync(assets, sidecar, "application/json", SidecarLimit, ct);
            using var json = JsonDocument.Parse(data.AsMemory());
            if (Property(json.RootElement, "tokens").ValueKind != JsonValueKind.Array)
                throw new JsonException("Invalid AudioPod timestamps sidecar.");
            timestamps = NativeMediaOptions.SafeResult(json.RootElement, key);
        }

        var metadata = JsonSerializer.SerializeToElement(new
        {
            duration_seconds = HttpSpeechMedia.Number(result.Body, "total_duration"),
            timestamps
        }, Json);
        return new SpeechProviderResponse(new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count) { Headers = { ContentType = new(actualMime) } },
            NativeMediaOptions.Metadata(Id, metadata)) { ResponseBody = metadata, ResponseHeaders = result.Headers };
    }

    private static string? OptionalString(JsonElement body, string field, int maxLength = 256)
    {
        var value = Property(body, field);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString()!.EnumerateRunes().Count() > maxLength)
            throw new ProviderRequestException($"Invalid AudioPod '{field}'.");
        return value.GetString();
    }
}
