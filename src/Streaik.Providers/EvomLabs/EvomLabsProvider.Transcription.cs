using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class EvomLabsProvider
{
    private static readonly HashSet<string> SttFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "audio", "file", "response_format", "stream", "timestamp_granularities", "timestamp_granularities[]" };

    private string SttKey()
    {
        var key = credentials.GetApiKey(Id);
        // A per-request STT credential wins, otherwise use the gateway's dedicated STT credential.
        if (IsSttKey(key)) return key!;
        return RequiredKey(credentials, EvomLabsRegistration.TranscriptionCredentialId);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        CheckTranscription(model);
        var key = SttKey();
        using var client = clients.CreateClient(Id);
        using var response = await SendTranscriptionAsync(client, audio, mediaType, fileName, language, Read(Id, options, SttFields), false, key, headers, ct);
        var native = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var result = SafeResult(native, key);
        var text = String(result, "text") ?? throw new JsonException("Evom Labs returned no transcription text.");
        var duration = Seconds(result, "duration_ms", 1000);
        return new() { Text = text, Language = String(result, "language"), DurationInSeconds = duration, Segments = [],
            ProviderMetadata = Metadata(Id, result), Response = new() { Timestamp = DateTime.UtcNow, ModelId = $"{Id}/{model}",
                Body = result, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        CheckTranscription(request.Model);
        var mediaType = request.InputAudioFormat?.Type;
        if (mediaType is null || !(mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            || mediaType is "video/mp4" or "video/webm") || request.Audio is not { Length: > 0 } encoded)
            throw new ProviderRequestException("Evom Labs requires a base64 audio file and MIME type.", 422);
        var extension = mediaType.Split(';')[0] switch
        {
            "audio/mpeg" => "mp3", "audio/ogg" => "ogg", "audio/webm" or "video/webm" => "webm",
            "audio/mp4" or "audio/x-m4a" => "m4a", "video/mp4" => "mp4", _ => "wav"
        };
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ProviderRequestException("Expected base64 audio.", 422); }
        if (bytes.Length == 0) throw new ProviderRequestException("Expected a nonempty audio file.", 422);
        using var audio = new MemoryStream(bytes, writable: false);
        await foreach (var part in StreamUploadAsync(request.Model, audio, mediaType, $"audio.{extension}", null,
            ReadScoped(Id, request.ProviderOptions, SttFields), request.IncludeRawChunks == true, headers, ct)) yield return part;
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamUploadAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement> options, bool raw, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        CheckTranscription(model);
        var key = SttKey();
        using var client = clients.CreateClient(Id);
        using var response = await SendTranscriptionAsync(client, audio, mediaType, fileName, language, options, true, key, headers, ct);
        if (response.Content.Headers.ContentType?.MediaType != "application/x-ndjson")
            throw new IOException("Evom Labs returned an unexpected transcription content type.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var started = false;
        double? duration = null;
        string emitted = "";
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.Length > 1024 * 1024) throw new IOException("Evom Labs transcription event exceeds the size limit.");
            using var doc = JsonDocument.Parse(line);
            var part = SafeResult(doc.RootElement, key);
            var type = String(part, "type");
            if (type == "started" && !started)
            {
                started = true;
                duration = Seconds(part, "duration_seconds");
                yield return new TranscriptionStreamStartPart();
                yield return new TranscriptionResponseMetadataPart { ModelId = $"{Id}/{model}", Timestamp = DateTime.UtcNow,
                    Headers = NativeHttp.SafeResponseMetadataHeaders(response), Body = part };
            }
            else if (type == "error")
            {
                if (!started) throw new ProviderRequestException("Evom Labs failed to transcribe audio.", 502);
                yield return new TranscriptionErrorPart { Error = part };
                yield break;
            }
            else if (type == "chunk" && started && String(part, "combined_text") is { } combined)
            {
                // Project the cumulative transcript into append-only deltas. The final result is authoritative.
                if (combined.StartsWith(emitted, StringComparison.Ordinal) && combined.Length > emitted.Length)
                {
                    var delta = combined[emitted.Length..];
                    emitted = combined;
                    yield return new TranscriptionDeltaPart { Delta = delta, ProviderMetadata = Metadata(Id, part) };
                }
            }
            else if (type == "final" && started && String(part, "text") is { } final)
            {
                if (raw) yield return new TranscriptionRawPart { RawValue = part };
                yield return new TranscriptionFinishPart { Text = final, Language = String(part, "language"),
                    DurationInSeconds = duration, ProviderMetadata = Metadata(Id, part) };
                yield break;
            }
            else throw new IOException("Unexpected Evom Labs transcription event.");
            if (raw) yield return new TranscriptionRawPart { RawValue = part };
        }
        throw new IOException("Evom Labs ended transcription without a final event.");
    }

    private static void CheckTranscription(string model)
    {
        if (model != Stt) throw new ProviderRequestException("Evom Labs transcription requires Loli 2.0.", 422);
    }

    private static async Task<HttpResponseMessage> SendTranscriptionAsync(HttpClient client, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement> options, bool stream, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        AddFile(form, "audio", audio, mediaType, fileName);
        var locale = !string.IsNullOrWhiteSpace(language) ? language : options.TryGetValue("language", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        if (!string.IsNullOrWhiteSpace(locale)) form.Add(new StringContent(locale), "language");
        return await SendAsync(client, HttpMethod.Post, stream ? "api/v1/stt/transcriptions?stream=true" : "api/v1/stt/transcriptions",
            form, "Bearer", key, headers, ct);
    }

    private static double? Seconds(JsonElement value, string name, int divisor = 1)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var amount)
            && double.IsFinite(amount) && amount >= 0 ? amount / divisor : null;
}
