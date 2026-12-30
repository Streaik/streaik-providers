using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class HttpFileTranscription
{
    internal static double? Number(JsonElement item, string name) => Property(item, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;

    internal static async Task<TranscriptionResponse> ReadTextAsync(HttpResponseMessage upstream, string id, string model,
        string key, string secondsField, CancellationToken ct)
    {
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        var headers = NativeHttp.SafeResponseMetadataHeaders(upstream);
        var seconds = Number(body, secondsField);
        return new()
        {
            Text = String(body, "text") ?? throw new JsonException($"Missing {id} transcript."), Language = String(body, "language"),
            DurationInSeconds = seconds is >= 0 ? seconds : null, Usage = seconds is >= 0 ? UsageCounts(body, secondsField) : null,
            ProviderMetadata = Metadata(id, body, headers),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = body, Headers = headers }
        };
    }

    internal static TranscriptionResponse TimedTranscript(JsonElement raw, string id, string model, string key,
        string durationField, HttpResponseMessage response)
    {
        var body = NativeMediaOptions.SafeResult(raw, key);
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        var words = Timings(body, "words", "text").Where(w => !string.IsNullOrWhiteSpace(w.Text)).ToArray();
        return new()
        {
            Text = String(body, "text") ?? throw new JsonException($"Missing {id} transcript."),
            Language = String(body, "language_code"), DurationInSeconds = Number(body, durationField),
            Words = words, Segments = Property(body, "segments").ValueKind == JsonValueKind.Array ? Timings(body, "segments", "text").ToArray() : words,
            Usage = UsageCounts(body, durationField), ProviderMetadata = Metadata(id, body, headers),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = body, Headers = headers }
        };
    }

    internal static IEnumerable<TranscriptionSegment> Timings(JsonElement raw, string array, string text)
    {
        foreach (var item in Array(Property(raw, array)))
            if (String(item, text) is { } value && Number(item, "start") is { } start && Number(item, "end") is { } end)
                yield return new() { Text = value, StartSecond = start, EndSecond = end };
    }

    internal static Dictionary<string, JsonElement> Metadata(string id, JsonElement body, Dictionary<string, string> headers, string? transactionId = null)
    {
        var metadata = body.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
        if (headers.Count > 0) metadata.TryAdd("headers", JsonSerializer.SerializeToElement(headers));
        if (transactionId is not null) metadata.TryAdd("transaction_id", JsonSerializer.SerializeToElement(transactionId));
        return NativeMediaOptions.Metadata(id, metadata);
    }

    // The upstream is a single upload, not a live microphone session. Frame only its completed result.
    internal static async IAsyncEnumerable<StreamingTranscriptionPart> StreamAsync(ITranscriptionProvider provider,
        StreamingTranscriptionRequest request, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var encoded = request.Audio;
        var format = request.InputAudioFormat.Type;
        if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var separator = encoded.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
            if (separator <= 5) throw new ProviderRequestException("Invalid audio data URL.");
            format = encoded[5..separator];
            encoded = encoded[(separator + 8)..];
        }
        var (mediaType, extension) = FileType(format);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        if (bytes.Length == 0) throw new ProviderRequestException("Audio must not be empty.");
        await using var audio = new MemoryStream(bytes, writable: false);
        var result = await provider.TranscribeAsync(request.Model, audio, mediaType, "audio." + extension, null, request.ProviderOptions, headers, ct);
        yield return new TranscriptionStreamStartPart { Warnings = result.Warnings };
        yield return new TranscriptionResponseMetadataPart { ModelId = request.Model, Timestamp = result.Response?.Timestamp,
            Headers = result.Response?.Headers, Body = result.Response?.Body };
        if (request.IncludeRawChunks == true && result.Response?.Body is JsonElement raw) yield return new TranscriptionRawPart { RawValue = raw };
        if (result.Text.Length > 0) yield return new TranscriptionDeltaPart { Delta = result.Text };
        yield return new TranscriptionFinishPart { Text = result.Text, Segments = result.Segments, Language = result.Language,
            DurationInSeconds = result.DurationInSeconds, ProviderMetadata = result.ProviderMetadata, Usage = result.Usage };
    }

    internal static (string Mime, string Extension) FileType(string type) => type.Trim().ToLowerInvariant() switch
    {
        "wav" or "wave" or "audio/wav" or "audio/wave" or "audio/x-wav" => ("audio/wav", "wav"),
        "mp3" or "mpeg" or "audio/mp3" or "audio/mpeg" => ("audio/mpeg", "mp3"),
        "m4a" or "mp4" or "audio/mp4" or "audio/m4a" or "audio/x-m4a" => ("audio/mp4", "m4a"),
        "flac" or "audio/x-flac" or "audio/flac" => ("audio/flac", "flac"),
        "ogg" or "opus" or "audio/ogg" or "audio/opus" => ("audio/ogg", "ogg"),
        "webm" or "audio/webm" => ("audio/webm", "webm"),
        var mime when mime.StartsWith("audio/", StringComparison.Ordinal) || mime.StartsWith("video/", StringComparison.Ordinal) => (mime, mime[6..]),
        _ => throw new ProviderRequestException("An audio file format is required.", 415)
    };
}
