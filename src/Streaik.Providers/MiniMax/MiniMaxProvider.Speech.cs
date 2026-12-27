using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class MiniMaxProvider : ISpeechProvider, IStreamingSpeechEventsProvider
{
    private const int AudioLimit = 32 * 1024 * 1024;
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "text", "input", "stream", "output_format", "voice", "speed", "response_format", "stream_format", "instructions" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (payload, format) = SpeechPayload(request, NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields), false);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "v1/t2a_v2", payload, Bearer(key), headers, Json, ct);
        EnsureSuccess(raw, key);
        var bytes = DecodeAudio(String(Property(raw, "data"), "audio"), AudioLimit);
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(SpeechMime(format));
        var metadata = SpeechMetadata(raw, key);
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, metadata))
        {
            RequestBody = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(payload, Json), key), ResponseBody = metadata,
            ResponseHeaders = NativeHttp.SafeResponseMetadataHeaderValues(upstream),
            Usage = MediaHttp.UsageCounts(Property(raw, "extra_info"), "usage_characters", "usage_voice_count")
        };
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEvents(request, NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields), headers, false, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("MiniMax speech requires text parts.");
        var defaults = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechFields);
        var first = Effective(request.Text[0]);
        foreach (var part in request.Text.Skip(1))
        {
            var (options, voice) = Effective(part);
            if (first.Voice != voice || !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(first.Options), JsonSerializer.SerializeToElement(options)))
                throw new ProviderRequestException("MiniMax speech requires the same voice and provider options for all text parts.");
        }
        return SpeechEvents(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)), Voice = first.Voice,
            Speed = request.Speed, Instructions = request.Instructions, ResponseFormat = request.OutputFormat?.Type },
            first.Options, headers, request.IncludeRawChunks == true, ct, request.Language, request.OutputFormat?.Rate);

        (Dictionary<string, JsonElement> Options, string? Voice) Effective(StreamingSpeechTextPart part)
        {
            var options = new Dictionary<string, JsonElement>(defaults, StringComparer.Ordinal);
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechFields)) options[name] = value;
            return (options, part.Voice ?? request.Voice);
        }
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEvents(AudioSpeechRequest request, Dictionary<string, JsonElement> options,
        IReadOnlyDictionary<string, string> headers, bool rawChunks, [EnumeratorCancellation] CancellationToken ct, string? language = null, double? rate = null)
    {
        var (payload, format) = SpeechPayload(request, options, true, language, rate);
        using var client = CreateClient();
        var key = ApiKey();
        var warnings = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
        yield return new SpeechStreamStartPart { Warnings = warnings };
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow };
        var received = 0;
        var metadata = new JsonObject();
        await foreach (var raw in NativeHttp.StreamAsync<JsonObject, JsonElement>(client, "v1/t2a_v2", payload, Bearer(key), headers, Json,
            frame => Property(Property(frame, "data"), "status") is { ValueKind: JsonValueKind.Number } status && status.TryGetInt32(out var number) && number == 2, ct))
        {
            EnsureSuccess(raw, key);
            foreach (var (name, value) in SpeechMetadata(raw, key)) metadata[name] = value?.DeepClone();
            if (rawChunks) yield return new SpeechRawPart { RawValue = NativeMediaOptions.SafeResult(raw, key) };
            if (String(Property(raw, "data"), "audio") is { Length: > 0 } hex)
            {
                var bytes = DecodeAudio(hex, AudioLimit - received);
                received += bytes.Length;
                yield return new SpeechAudioPart { Audio = Convert.ToBase64String(bytes), AudioFormat = new() { Type = format, Rate = rate } };
            }
        }
        if (received == 0) throw new JsonException("MiniMax returned no speech audio.");
        var usage = JsonSerializer.SerializeToElement(metadata["extra_info"]);
        yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, metadata), Usage = usage.ValueKind == JsonValueKind.Object
            ? new() { InputCharacters = Property(usage, "usage_characters") is { ValueKind: JsonValueKind.Number } count && count.TryGetInt32(out var characters) ? characters : null } : null };
    }

    private static (JsonObject Body, string Format) SpeechPayload(AudioSpeechRequest request, Dictionary<string, JsonElement> options,
        bool stream, string? language = null, double? rate = null)
    {
        if (!IsCurrentSpeechModel(request.Model)) throw new ProviderRequestException("Unsupported MiniMax speech model.");
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Speech input text is required.");
        var payload = ToObject(options);
        var voice = ReadSettings("voice_setting");
        var audio = ReadSettings("audio_setting");
        var format = (request.ResponseFormat ?? String(options.GetValueOrDefault("audio_setting"), "format") ?? "mp3").Trim().ToLowerInvariant();
        if (format is not ("mp3" or "wav" or "flac" or "pcm" or "opus" or "pcmu_raw" or "pcmu_wav"))
            throw new ProviderRequestException("Unsupported MiniMax speech output format.");
        if (rate is { } hz && (hz <= 0 || hz > int.MaxValue || hz != Math.Truncate(hz)))
            throw new ProviderRequestException("Speech sample rate must be a positive integer.");
        voice["voice_id"] = request.Voice ?? String(options.GetValueOrDefault("voice_setting"), "voice_id") ?? "English_Insightful_Speaker";
        voice["speed"] = Math.Clamp(request.Speed ?? Number(voice, "speed", 1), 0.5, 2);
        voice["vol"] = Math.Clamp(Number(voice, "vol", 1), double.Epsilon, 10);
        voice["pitch"] = Math.Clamp((int)Number(voice, "pitch", 0), -12, 12);
        audio["format"] = format;
        if (rate is { } sampleRate) audio["sample_rate"] = (int)sampleRate;
        payload["model"] = request.Model;
        payload["text"] = request.Input;
        payload["stream"] = stream;
        payload["output_format"] = "hex";
        var rawLanguage = options.GetValueOrDefault("language");
        payload["language_boost"] ??= LanguageBoost(language ?? (rawLanguage.ValueKind == JsonValueKind.String ? rawLanguage.GetString() : null));
        if (payload["language_boost"] is null) payload.Remove("language_boost");
        payload.Remove("language");
        return (payload, format);

        JsonObject ReadSettings(string name)
        {
            if (payload[name] is JsonObject settings) return settings;
            if (payload[name] is not null) throw new ProviderRequestException($"MiniMax '{name}' must be an object.");
            var defaults = new JsonObject();
            payload[name] = defaults;
            return defaults;
        }

        static double Number(JsonObject obj, string name, double fallback)
            => obj[name] is JsonValue field && field.TryGetValue<double>(out var number) ? number : fallback;
    }

    private static string? LanguageBoost(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return null;
        var code = language.Trim().Split('-', '_')[0].ToLowerInvariant();
        if (code is "auto" or "yue" or "zh" or "nb" or "nn" or "fil") return code switch
            { "yue" => "Chinese,Yue", "zh" => "Chinese", "nb" or "nn" => "Norwegian", "fil" => "Filipino", _ => "auto" };
        if (code.Length is not (2 or 3)) return null;
        try { return CultureInfo.GetCultureInfo(code).EnglishName.Split(" (", 2)[0]; }
        catch (CultureNotFoundException) { return null; }
    }

    private static JsonObject SpeechMetadata(JsonElement raw, string key)
    {
        var safe = ToObject(NativeMediaOptions.SafeResult(raw, key));
        if (safe["data"] is JsonObject data) data.Remove("audio");
        return safe;
    }

    private static byte[] DecodeAudio(string? hex, int remaining)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length % 2 != 0 || hex.Length / 2 > remaining)
            throw new JsonException("MiniMax returned missing or oversized speech audio.");
        try { return Convert.FromHexString(hex); }
        catch (FormatException ex) { throw new JsonException("MiniMax returned invalid hex audio.", ex); }
    }

    private static string SpeechMime(string format) => format switch
    { "mp3" => "audio/mpeg", "opus" => "audio/ogg", "pcmu_raw" => "audio/basic", "pcmu_wav" => "audio/wav", _ => "audio/" + format };
}
