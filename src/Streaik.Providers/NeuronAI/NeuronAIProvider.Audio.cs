using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.NeuronAI;

internal sealed partial class NeuronAIProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "response_format", "stream", "stream_format", "instructions" };
    private static readonly HashSet<string> SttControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "response_format", "stream" };

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = request.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        return SendSpeechAsync(model, Property(request, "input"), Property(request, "voice"), Property(request, "response_format"), fields, headers, ct);
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = request.AdditionalProperties is null ? new() : new Dictionary<string, JsonElement>(request.AdditionalProperties);
        if (request.Speed is { } speed) NativeMediaOptions.Set(fields, "speed", speed);
        return SendSpeechAsync(request.Model, JsonSerializer.SerializeToElement(request.Input),
            request.Voice is { } voice ? JsonSerializer.SerializeToElement(voice) : default,
            request.ResponseFormat is { } format ? JsonSerializer.SerializeToElement(SpeechWire.Format(format)) : default, fields, headers, ct);
    }

    private Task<HttpResponseMessage> SendSpeechAsync(string model, JsonElement input, JsonElement voice, JsonElement format,
        Dictionary<string, JsonElement> fields, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(model)) throw new ProviderRequestException("Unknown NeuronAI speech model.", 404);
        var body = NativeMediaOptions.Read(Id, fields, SpeechControls, legacyMetadata: true);
        if (input.ValueKind == JsonValueKind.String) body["text"] = input;
        if (body.GetValueOrDefault("text") is not { ValueKind: JsonValueKind.String } text || string.IsNullOrWhiteSpace(text.GetString()))
            throw new ProviderRequestException("NeuronAI speech requires text.");
        if (model.StartsWith(Speech + "/", StringComparison.Ordinal)) NativeMediaOptions.Set(body, "voice_id", model[(Speech.Length + 1)..]);
        else if (voice.ValueKind == JsonValueKind.String) body.TryAdd("voice_id", voice);
        if (format.ValueKind == JsonValueKind.String) body.TryAdd("format", format);
        var actual = body.GetValueOrDefault("format") is { ValueKind: JsonValueKind.String } selected ? selected.GetString()! : "mp3";
        var key = ApiKey();
        return SpeechWire.SendAsync(CreateClient(), Id, body, NativeHttp.Bearer(key), headers, actual, false, ct, "tts/synthesize",
            responseHeaders: response => MediaHeaders(response, key));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, SttControls, legacyMetadata: true);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        using var form = BuildSttForm(model, fields);
        AddFile(form, "file", audio, mediaType, fileName);
        using var response = await SendSttAsync(form, headers, ct);
        var key = ApiKey();
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var data = Property(raw, "data");
        var text = String(data, "text") ?? throw new JsonException("Missing NeuronAI transcription text.");
        return new()
        {
            Text = text, Language = String(data, "language"), DurationInSeconds = Number(data, "duration_seconds"),
            Segments = Array(Property(data, "segments")).Select(segment => new TranscriptionSegment
            {
                Text = String(segment, "text") ?? "", StartSecond = Number(segment, "start") ?? 0, EndSecond = Number(segment, "end") ?? 0
            }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { ModelId = model, Body = raw, Timestamp = DateTime.UtcNow, Headers = MediaHeaders(response, key) }
        };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file");
        if (request.Files.Count != 1 || file?.Length is not > 0) throw new ProviderRequestException("Expected one nonempty audio file.");
        if (bool.TryParse(request["stream"], out var stream) && stream || request["response_format"].ToString() is not ("" or "json"))
            throw new ProviderRequestException("NeuronAI transcription returns batch JSON only.", 422);
        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in request)
        {
            if (SttControls.Contains(name)) continue;
            if (name is Id or "providerOptions" or "providerMetadata")
            {
                try { fields[name] = JsonSerializer.Deserialize<JsonElement>(value.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else fields[name] = JsonSerializer.SerializeToElement(value.Count > 1 ? (object)value.ToArray() : value.ToString());
        }
        using var form = BuildSttForm(model, NativeMediaOptions.Read(Id, fields, SttControls, legacyMetadata: true));
        AddFile(form, "file", file);
        return await SendSttAsync(form, headers, ct);
    }

    private MultipartFormDataContent BuildSttForm(string model, Dictionary<string, JsonElement> fields)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown NeuronAI transcription model.", 404);
        if (fields.GetValueOrDefault("language").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            NativeMediaOptions.Set(fields, "language", "auto");
        var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
        {
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
            if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray()) form.Add(new StringContent(item.ToString()), name);
            }
            else form.Add(new StringContent(value.ToString()), name);
        }
        return form;
    }

    private async Task<HttpResponseMessage> SendSttAsync(MultipartFormDataContent form, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await SendAsync(client, HttpMethod.Post, "stt/transcribe", form, "Bearer", ApiKey(), headers, ct);
    }

    private static double? Number(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;
}
