using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class Db60Provider : ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, IStreamingTranscriptionProvider
{
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "input", "text", "model", "model_id", "voice", "stream", "stream_format", "response_format", "outputFormat" };
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase)
        { "file", "model", "stream", "response_format", "timestamp_granularities", "timestamp_granularities[]" };

    private static JsonObject Synthesis(AudioSpeechRequest request, double? rate = null)
    {
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 5000) throw new ProviderRequestException("60dB requires 1–5000 characters.");
        var fields = Read(Id, request.AdditionalProperties, SpeechFields, legacyMetadata: true);
        var body = ToObject(fields);
        var model = request.Model;
        var slash = model.LastIndexOf('/');
        if (slash > 0 && Guid.TryParseExact(model.AsSpan(slash + 1), "D", out var preset))
        {
            body["voice_id"] = preset.ToString();
            model = model[..slash];
        }
        else if (request.Voice is { } voice) body["voice_id"] = voice;
        else if (body["voice_id"] is null && request.AdditionalProperties?.GetValueOrDefault("voice") is { ValueKind: JsonValueKind.String } selected)
            body["voice_id"] = selected.GetString();
        if (body["voice_id"] is not JsonValue id || !id.TryGetValue<string>(out var value) || string.IsNullOrWhiteSpace(value))
            throw new ProviderRequestException("Select a 60dB voice.", 422);
        body["text"] = request.Input;
        body["model_id"] = model;
        if (request.Speed is { } speed) body["speed"] = speed;
        if (request.Instructions is { } direction) body["direction"] = direction;
        if (body.Remove("language", out var language)) body["target_language"] ??= language;
        body["audio_config"] ??= new JsonObject();
        if (body["audio_config"] is not JsonObject config) throw new ProviderRequestException("Expected audio_config object.");
        if (rate is not null) config["sample_rate_hertz"] = rate;
        if (body.Remove("sample_rate", out var sampleRate)) config["sample_rate_hertz"] ??= sampleRate;
        if (body.Remove("audio_encoding", out var encoding)) config["audio_encoding"] ??= encoding;
        var format = request.ResponseFormat ?? StringOption(request.AdditionalProperties ?? new(), "response_format");
        config["audio_encoding"] ??= format?.ToLowerInvariant() switch
        {
            "opus" or "ogg" or "audio/ogg" => "OGG_OPUS",
            "wav" or "audio/wav" or "pcm" or "audio/pcm" or null or "" => "LINEAR16",
            _ => throw new ProviderRequestException("60dB supports WAV or Ogg Opus.", 422)
        };
        return body;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Synthesis(request);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "/tts-synthesize", body, Bearer(key), headers, Json, ct);
        if (Property(raw, "success").ValueKind == JsonValueKind.False || String(raw, "audio_base64") is not { Length: > 0 } encoded)
            throw new IOException("60dB did not return a complete audio file.");
        var audio = new ByteArrayContent(Convert.FromBase64String(encoded));
        audio.Headers.ContentType = new(String(raw, "output_format") == "ogg" || String(raw, "encoding") == "OGG_OPUS" ? "audio/ogg" : "audio/wav");
        var details = ToObject(SafeResult(raw, key));
        details.Remove("audio_base64");
        details.Remove("audioContent");
        return new SpeechProviderResponse(audio, Metadata(Id, details)) { ResponseBody = details,
            Usage = NativeUsage(raw) ?? UsageCounts(raw, "duration_seconds") };
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync(Synthesis(request), headers, false, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var input = new AudioSpeechRequest { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Speed = request.Speed, Voice = request.Voice, Instructions = request.Instructions, ResponseFormat = request.OutputFormat?.Type,
            AdditionalProperties = ReadScoped(Id, request.ProviderOptions, SpeechFields) };
        if (request.Language is { } language) input.AdditionalProperties.TryAdd("target_language", JsonSerializer.SerializeToElement(language));
        return StreamAsync(Synthesis(input, request.OutputFormat?.Rate), headers, request.IncludeRawChunks == true, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamAsync(JsonObject body, IReadOnlyDictionary<string, string> headers,
        bool includeRaw, [EnumeratorCancellation] CancellationToken ct)
    {
        var config = body["audio_config"]!.AsObject();
        config["sample_rate_hertz"] ??= 48000;
        var format = new AudioFormat { Type = config["audio_encoding"]!.ToString() == "OGG_OPUS" ? "ogg" : "pcm",
            Rate = config["sample_rate_hertz"]!.Deserialize<double>() };
        var key = ApiKey();
        using var client = CreateClient();
        using var message = NativeHttp.Post("/tts-stream", body, Bearer(key), headers, Json, "application/x-ndjson");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        yield return new SpeechStreamStartPart();
        var received = false;
        var metadata = new JsonObject();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var chunk = SafeResult(JsonSerializer.Deserialize<JsonElement>(line), key);
            if (String(chunk, "type") == "error") throw new IOException("60dB speech stream failed.");
            if (includeRaw) yield return new SpeechRawPart { RawValue = chunk };
            var result = Property(chunk, "result");
            if (result.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid speech chunk.");
            foreach (var field in result.EnumerateObject()) if (field.Name != "audioContent") metadata[field.Name] = Copy(field.Value);
            if (String(result, "audioContent") is not { Length: > 0 } data) continue;
            if (!System.Buffers.Text.Base64.IsValid(data)) throw new JsonException("Invalid speech audio.");
            received = true;
            yield return new SpeechAudioPart { Audio = data, AudioFormat = format };
        }
        if (!received) throw new IOException("60dB returned no speech audio.");
        yield return new SpeechFinishPart { ProviderMetadata = Metadata(Id, metadata) };
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = Read(Id, options, TranscriptionFields, legacyMetadata: true);
        if (!string.IsNullOrWhiteSpace(language)) Set(fields, "language", language);
        if (fields.Remove("prompt", out var prompt)) fields.TryAdd("context", prompt);
        var bytes = await BoundedBytesAsync(audio, 10 * 1024 * 1024, ct);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, false), mediaType, fileName);
        AddFields(form, ToObject(fields)); // /stt has no model selector.
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "/stt", form, "Bearer", key, headers, ct, body => String(body, "error_code"));
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var safeHeaders = HttpSpeechAudio.Headers(response, key);
        return new()
        {
            Text = String(raw, "text") ?? throw new JsonException("Missing 60dB transcript."), Language = String(raw, "language"),
            Segments = HttpFileTranscription.Timings(raw, "segments", "text").ToArray(), DurationInSeconds = HttpFileTranscription.Number(raw, "duration_sec"),
            Usage = NativeUsage(raw) ?? UsageCounts(raw, "duration_sec"), ProviderMetadata = HttpFileTranscription.Metadata(Id, raw, safeHeaders),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw, Headers = safeHeaders }
        };
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => HttpFileTranscription.StreamAsync(this, request, headers, ct);
}
