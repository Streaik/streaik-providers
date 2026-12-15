using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class XiaomiMIMOProvider
{
    private const string AudioPath = "chat/completions";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "messages", "stream", "input", "file", "stream_format", "store", "background", "previous_response_id", "conversation"
    };

    private static Dictionary<string, JsonElement> Options(IReadOnlyDictionary<string, JsonElement>? input)
    {
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (input?.TryGetValue("providerMetadata", out var legacy) == true)
        {
            if (legacy.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("providerMetadata must be an object.");
            if (legacy.TryGetProperty(Id, out var scoped)) options = Scoped(new Dictionary<string, JsonElement> { [Id] = scoped });
        }
        foreach (var (name, value) in NativeMediaOptions.Read(Id, input, Reserved)) options[name] = value;
        return options;
    }

    private static Dictionary<string, JsonElement> Scoped(IReadOnlyDictionary<string, JsonElement>? input)
        => NativeMediaOptions.ReadScoped(Id, input, Reserved);

    private static Dictionary<string, JsonElement> TakeObject(Dictionary<string, JsonElement> options, string name)
    {
        if (!options.Remove(name, out var value) || value.ValueKind == JsonValueKind.Null) return new(StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"MiMo {name} must be an object.");
        return value.Deserialize<Dictionary<string, JsonElement>>()!;
    }

    private static string? TakeString(Dictionary<string, JsonElement> options, params string[] names)
    {
        string? result = null;
        foreach (var name in names)
            if (options.Remove(name, out var value) && value.ValueKind != JsonValueKind.Null)
            {
                if (value.ValueKind != JsonValueKind.String) throw new ProviderRequestException($"MiMo {name} must be a string.");
                if (value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)) result ??= text.Trim();
            }
        return result;
    }

    private static Dictionary<string, JsonElement> AudioBody(Dictionary<string, JsonElement> options, string model, object messages, bool stream)
    {
        NativeMediaOptions.Set(options, "model", model);
        NativeMediaOptions.Set(options, "messages", messages);
        NativeMediaOptions.Set(options, "stream", stream);
        return options;
    }

    private static JsonElement Payload(JsonElement frame, string name)
        => Array(Property(frame, "choices")).Select(choice => Property(choice, name)).FirstOrDefault(part => part.ValueKind == JsonValueKind.Object);

    private async IAsyncEnumerable<JsonElement> AudioFrames(Dictionary<string, JsonElement> body, string key,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var frame in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, JsonElement>(client, AudioPath, body,
            Bearer(key), headers, Json, _ => false, ct))
        {
            if (Property(frame, "error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                throw new IOException("MiMo returned an audio stream error.");
            yield return frame;
        }
    }

    private async Task<(JsonElement Body, Dictionary<string, string> Headers)> PostAudioAsync(Dictionary<string, JsonElement> body,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var result = await NativeHttp.PostJsonAsync(client, AudioPath, body, Bearer(key), headers, Json, ct);
        return (result.Body, NativeHttp.SafeResponseMetadataHeaders(result.Headers)
            .Where(header => header.Value is not null && !header.Value.Contains(key, StringComparison.Ordinal))
            .ToDictionary(header => header.Key, header => header.Value!, StringComparer.OrdinalIgnoreCase));
    }

    private static byte[] Base64(string text, bool upstream = false)
    {
        try
        {
            var bytes = Convert.FromBase64String(text);
            if (bytes.Length != 0) return bytes;
        }
        catch (FormatException) { }
        if (upstream) throw new IOException("MiMo returned invalid Base64 audio.");
        throw new ProviderRequestException("MiMo requires nonempty Base64 audio.");
    }

    private static string AsrFormat(string? type) => type?.Trim().ToLowerInvariant() switch
    {
        "audio/mpeg" or "audio/mp3" or "mp3" => "mp3",
        "audio/wav" or "audio/wave" or "audio/x-wav" or "wav" => "wav",
        _ => throw new ProviderRequestException("MiMo supports MP3 and WAV audio.", 415)
    };

    private static string AudioMime(string format) => format switch { "wav" => "audio/wav", "mp3" => "audio/mpeg", _ => "audio/pcm" };

    private static string InlineAudio(string value, string format)
    {
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma <= 12 || !value[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                || AsrFormat(value[5..(comma - 7)]) != format)
                throw new ProviderRequestException("MiMo audio data URL must contain Base64 of the supplied format.");
            value = value[(comma + 1)..];
        }
        return $"data:{AudioMime(format)};base64,{Convert.ToBase64String(Base64(value))}";
    }

    private static long? Count(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } count && count.TryGetInt64(out var result) ? result : null;

    private static double? Seconds(JsonElement usage)
        => Property(usage, "seconds") is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var seconds) ? seconds : null;

    private static (Dictionary<string, JsonElement> Body, string Language) TranscriptionBody(string model, string encoded, string mediaType,
        string? language, Dictionary<string, JsonElement> options, bool stream)
    {
        if (model != Asr) throw new ProviderRequestException("Select the mimo-v2.5-asr model for MiMo transcription.");
        var format = AsrFormat(mediaType);
        var asr = TakeObject(options, "asr_options");
        var legacyLanguage = TakeString(options, "language");
        var selected = (TakeString(asr, "language") ?? (string.IsNullOrWhiteSpace(language) ? legacyLanguage : language.Trim()) ?? "auto").ToLowerInvariant();
        if (selected is not ("auto" or "zh" or "en")) throw new ProviderRequestException("MiMo ASR language must be auto, zh, or en.");
        NativeMediaOptions.Set(asr, "language", selected);
        NativeMediaOptions.Set(options, "asr_options", asr);
        // These OpenAI form controls are not supported by MiMo's ASR model.
        foreach (var field in new[] { "prompt", "temperature", "timestamp_granularities", "timestamp_granularities[]", "response_format" })
            options.Remove(field);
        var messages = new[] { new { role = "user", content = new[] { new { type = "input_audio", input_audio = new { data = InlineAudio(encoded, format), format } } } } };
        return (AudioBody(options, model, messages, stream), selected);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (body, selected) = TranscriptionBody(model, await EncodeAsync(audio, ct), mediaType, language, Options(options), false);
        var key = ApiKey();
        var result = await PostAudioAsync(body, key, headers, ct);
        var text = String(Payload(result.Body, "message"), "content") ?? throw new JsonException("MiMo returned no transcript.");
        var raw = NativeMediaOptions.SafeResult(result.Body, key);
        return new() { Text = text, Language = selected == "auto" ? null : selected,
            DurationInSeconds = Seconds(Property(raw, "usage")), ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { ModelId = model, Body = raw, Headers = result.Headers, Timestamp = DateTime.UtcNow } };
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => TranscriptionEvents(request.Model, request.Audio, request.InputAudioFormat.Type, null, Scoped(request.ProviderOptions), headers, request.IncludeRawChunks == true, ct);

    internal async IAsyncEnumerable<StreamingTranscriptionPart> StreamUploadAsync(string model, Stream audio, string mediaType, string? language,
        IReadOnlyDictionary<string, JsonElement> options, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var encoded = await EncodeAsync(audio, ct);
        await foreach (var part in TranscriptionEvents(model, encoded, mediaType, language, Options(options), headers, false, ct)) yield return part;
    }

    private static async Task<string> EncodeAsync(Stream audio, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await audio.CopyToAsync(buffer, ct);
        return Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private async IAsyncEnumerable<StreamingTranscriptionPart> TranscriptionEvents(string model, string encoded, string mediaType, string? language,
        Dictionary<string, JsonElement> options, IReadOnlyDictionary<string, string> headers, bool includeRaw, [EnumeratorCancellation] CancellationToken ct)
    {
        var (body, selected) = TranscriptionBody(model, encoded, mediaType, language, options, true);
        var key = ApiKey();
        var text = new StringBuilder();
        JsonElement last = default;
        JsonElement usage = default;
        await foreach (var frame in AudioFrames(body, key, headers, ct))
        {
            if (last.ValueKind == JsonValueKind.Undefined) yield return new TranscriptionStreamStartPart();
            last = NativeMediaOptions.SafeResult(frame, key);
            if (Property(last, "usage") is { ValueKind: JsonValueKind.Object } reported) usage = reported;
            if (includeRaw) yield return new TranscriptionRawPart { RawValue = last };
            if (String(Payload(frame, "delta"), "content") is { Length: > 0 } delta)
            {
                text.Append(delta);
                yield return new TranscriptionDeltaPart { Delta = delta, ProviderMetadata = NativeMediaOptions.Metadata(Id, last) };
            }
        }
        if (last.ValueKind == JsonValueKind.Undefined) throw new IOException("MiMo returned no transcription events.");
        yield return new TranscriptionFinishPart { Text = text.ToString(), Language = selected == "auto" ? null : selected,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, last), DurationInSeconds = Seconds(usage),
            Usage = usage.ValueKind == JsonValueKind.Object ? usage.Deserialize<Dictionary<string, JsonElement>>() : null };
    }
}
