using System.Buffers.Text;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GoogleGeminiProvider
{
    internal const string InteractionMediaKey = "googleInteractionMedia";

    internal static bool HasSingleChatFormat(JsonElement options, string type)
        => String(SingleChatFormat(Property(options, "response_format")), "type") == type;

    private static JsonElement SingleChatFormat(JsonElement format)
        => format.ValueKind == JsonValueKind.Array && format.GetArrayLength() == 1 ? format[0] : format;

    // Dedicated speech and video adapters return one modality. Keep the caller's
    // native object/array shape and reject mixed formats instead of dropping entries.
    internal static JsonElement? DedicatedChatFormat(JsonElement options, string type)
    {
        var format = Property(options, "response_format");
        if (format.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        var entry = SingleChatFormat(format);
        if (String(entry, "type") != type || String(entry, "delivery") is not (null or "inline"))
            throw new ProviderRequestException($"This Google route requires a single inline {type} response format.", 422);
        return format;
    }

    private static JsonObject JoinChatMedia(string type, List<JsonElement> fragments)
    {
        var part = new JsonObject { ["type"] = type };
        using var bytes = new MemoryStream();
        foreach (var fragment in fragments)
        {
            var data = ChatMediaBytes(fragment);
            if (bytes.Length + data.Length > InlineLimit) throw InvalidChatMedia();
            bytes.Write(data);
            foreach (var key in new[] { "mime_type", "sample_rate", "channels" })
            {
                var field = Property(fragment, key);
                if (field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
                var value = Copy(field);
                if (part[key] is { } current && !JsonNode.DeepEquals(current, value)) throw InvalidChatMedia();
                part[key] = value;
            }
        }
        part["data"] = Convert.ToBase64String(bytes.GetBuffer(), 0, (int)bytes.Length);
        return part;
    }

    private static JsonElement? ChatMedia(IEnumerable<JsonElement> steps, JsonElement result)
    {
        static bool IsMedia(JsonElement part) => String(part, "type") is "audio" or "video";
        var parts = steps.Where(step => String(step, "type") == "model_output")
            .SelectMany(step => Array(Property(step, "content"))).Where(IsMedia).ToArray();
        if (parts.Length == 0) parts = Array(Property(result, "outputs")).Where(IsMedia).ToArray();
        if (parts.Length == 0) return null;
        var files = new List<object>();
        long length = 0;
        foreach (var part in parts)
        {
            var mime = String(part, "mime_type");
            var data = String(part, "data");
            if (data is not { Length: > 0 } || (length += data.Length) > InlineLimit * 4L / 3 + 8
                || !Base64.IsValid(data.AsSpan(), out var count) || count > InlineLimit) throw InvalidChatMedia();
            if (String(part, "type") == "audio")
            {
                mime = AudioMime(mime);
                if (mime is "audio/l16" or "audio/alaw" or "audio/mulaw")
                {
                    var (audio, mediaType) = PlayableGoogleAudio(Convert.FromBase64String(data), part);
                    data = Convert.ToBase64String(audio);
                    mime = mediaType;
                }
            }
            else if ((mime ??= "video/mp4") is not ("video/mp4" or "video/webm" or "video/mpeg" or "video/mpg" or "video/mov"
                or "video/avi" or "video/x-flv" or "video/wmv" or "video/3gpp" or "video/jpeg2000")) throw InvalidChatMedia();
            files.Add(new { mediaType = mime, data });
        }
        return JsonSerializer.SerializeToElement(files, Json);
    }

    private static byte[] ChatMediaBytes(JsonElement part)
    {
        if (String(part, "data") is not { Length: > 0 } data || data.Length > InlineLimit * 4L / 3 + 8
            || !Base64.IsValid(data.AsSpan(), out var count) || count > InlineLimit) throw InvalidChatMedia();
        return Convert.FromBase64String(data);
    }

    // The card stores one playable payload. For raw telephony/PCM audio, its WAV
    // projection is reversible, so replay can restore Google's original codec.
    private static (string Mime, string Data, string? Codec) ReplayChatMedia(string type, string? mime, string data, JsonElement part)
    {
        var bytes = ChatMediaBytes(part);
        if (type == "audio")
        {
            mime = AudioMime(mime);
            if (mime is "audio/l16" or "audio/alaw" or "audio/mulaw")
            {
                var (wave, format) = PlayableGoogleAudio(bytes, part, reversible: true);
                return (format, Convert.ToBase64String(wave), ReferenceEquals(wave, bytes) ? null : mime);
            }
        }
        else if (type == "video")
        {
            if ((mime ??= "video/mp4") is not ("video/mp4" or "video/webm" or "video/mpeg" or "video/mpg" or "video/mov"
                or "video/avi" or "video/x-flv" or "video/wmv" or "video/3gpp" or "video/jpeg2000")) throw InvalidChatMedia();
        }
        else if (string.IsNullOrEmpty(mime)) throw InvalidChatMedia();
        return (mime, data, null);
    }

    private static bool TryRestoreChatMedia(string data, string? codec, out string restored)
    {
        restored = data;
        if (!Base64.IsValid(data, out var length) || length == 0 || length > InlineLimit) return false;
        if (codec is null) return true;
        var wave = Convert.FromBase64String(data);
        if (wave.Length <= 44 || !wave.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !wave.AsSpan(36, 4).SequenceEqual("data"u8)) return false;
        var pcm = wave.AsSpan(44);
        if (codec == "audio/l16") { restored = Convert.ToBase64String(pcm); return true; }
        if (codec is not ("audio/alaw" or "audio/mulaw") || pcm.Length % 2 != 0) return false;
        var aLaw = codec == "audio/alaw";
        var codes = Enumerable.Range(0, 256).ToDictionary(code => ReplayG711Sample(code, aLaw), code => (byte)code);
        var bytes = new byte[pcm.Length / 2];
        for (var index = 0; index < bytes.Length; index++)
            if (!codes.TryGetValue(BinaryPrimitives.ReadInt16LittleEndian(pcm[(index * 2)..]), out bytes[index])) return false;
        restored = Convert.ToBase64String(bytes);
        return true;
    }

    private static string AudioMime(string? mime) => mime?.Split(';', 2)[0].Trim().ToLowerInvariant() switch
    {
        null or "audio/l16" => "audio/l16",
        "audio/mp3" => "audio/mpeg",
        "audio/ogg_opus" or "audio/opus" => "audio/ogg",
        "audio/wav" or "audio/mpeg" or "audio/ogg" or "audio/aiff" or "audio/aac" or "audio/flac" or "audio/m4a"
            or "audio/webm" or "audio/alaw" or "audio/mulaw" => mime.Split(';', 2)[0].Trim().ToLowerInvariant(),
        _ => throw InvalidChatMedia()
    };

    private static (byte[] Bytes, string Mime) PlayableGoogleAudio(byte[] bytes, JsonElement part, bool reversible = false)
    {
        if (bytes.Length >= 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            return (bytes, "audio/wav");
        var raw = String(part, "mime_type");
        var mime = AudioMime(raw);
        if (mime is not ("audio/l16" or "audio/alaw" or "audio/mulaw")) return (bytes, mime);
        var rate = AudioNumber("sample_rate", "rate", mime == "audio/l16" ? 24000 : 8000, 192000);
        var channels = AudioNumber("channels", "channels", 1, 8);
        if (mime != "audio/l16")
        {
            if (bytes.Length > (InlineLimit - 44) / 2) throw InvalidChatMedia();
            var pcm = new byte[bytes.Length * 2];
            for (var i = 0; i < bytes.Length; i++)
            {
                var sample = reversible ? ReplayG711Sample(bytes[i], mime == "audio/alaw") : DecodeG711(bytes[i], mime == "audio/alaw");
                pcm[i * 2] = (byte)sample;
                pcm[i * 2 + 1] = (byte)(sample >> 8);
            }
            bytes = pcm;
        }
        if (bytes.Length % (channels * 2) != 0 || bytes.Length > InlineLimit - 44) throw InvalidChatMedia();
        return (WrapPcmAsWave(bytes, rate, channels), "audio/wav");

        int AudioNumber(string key, string parameter, int fallback, int max)
        {
            if (Property(part, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number))
                return number > 0 && number <= max ? number : throw InvalidChatMedia();
            var field = raw?.Split(';').Skip(1).Select(item => item.Trim())
                .FirstOrDefault(item => item.StartsWith(parameter + "=", StringComparison.OrdinalIgnoreCase));
            return field is not null && int.TryParse(field.AsSpan(parameter.Length + 1), out number) && number > 0 && number <= max
                ? number : fallback;
        }
    }

    // µ-law has two zero codes. A one-LSB distinction preserves the original byte
    // without storing a second payload, and is inaudible at 16-bit playback depth.
    private static int ReplayG711Sample(int code, bool aLaw) => !aLaw && code == 127 ? -1 : DecodeG711(code, aLaw);

    private static int DecodeG711(int value, bool aLaw)
    {
        if (aLaw)
        {
            value ^= 0x55;
            var exponent = (value >> 4) & 7;
            var sample = (value & 15) << 4;
            sample = exponent == 0 ? sample + 8 : (sample + 264) << (exponent - 1);
            return (value & 128) == 0 ? -sample : sample;
        }
        value ^= 255;
        var magnitude = (((value & 15) * 8 + 132) << ((value >> 4) & 7)) - 132;
        return (value & 128) == 0 ? magnitude : -magnitude;
    }

    private static ProviderRequestException InvalidChatMedia() => new("Google did not return supported inline audio or video.", 502);
}
