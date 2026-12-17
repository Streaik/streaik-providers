using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MessagePack;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class FishAudioProvider
{
    private static HttpContent SpeechContent(Dictionary<string, object?> body)
    {
        if (body.GetValueOrDefault("references") is not JsonElement { ValueKind: not JsonValueKind.Null })
            return JsonContent.Create(body, options: Json);

        var writer = new MessagePackWriter();

        try
        {
            var payload = JsonSerializer.SerializeToElement(body, Json);
            writer.WriteMapHeader(payload.EnumerateObject().Count());

            foreach (var field in payload.EnumerateObject())
            {
                writer.WriteString(field.Name);

                if (field.Name == "references")
                    WriteReferences(ref writer, field.Value, true);
                else
                    WriteJson(ref writer, field.Value);
            }

            return new ByteArrayContent(writer.ToArray())
            {
                Headers =
                {
                    ContentType = new MediaTypeHeaderValue("application/msgpack")
                }
            };
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static void WriteReferences(ref MessagePackWriter writer, JsonElement value, bool speakersAllowed)
    {
        if (value.ValueKind != JsonValueKind.Array)
            throw new ProviderRequestException("Fish Audio references must be an array.");

        writer.WriteArrayHeader(value.GetArrayLength());

        var grouped = speakersAllowed &&
            value.GetArrayLength() > 0 &&
            value[0].ValueKind == JsonValueKind.Array;

        foreach (var sample in value.EnumerateArray())
        {
            if (grouped)
            {
                WriteReferences(ref writer, sample, false);
                continue;
            }

            if (sample.ValueKind != JsonValueKind.Object ||
                !sample.TryGetProperty("audio", out var audio) ||
                audio.ValueKind != JsonValueKind.String ||
                !audio.TryGetBytesFromBase64(out var bytes) ||
                bytes.Length == 0 ||
                !sample.TryGetProperty("text", out var text) ||
                text.ValueKind != JsonValueKind.String)
                throw new ProviderRequestException(
                    "Fish Audio references require base64 audio and a text transcript.");

            writer.WriteMapHeader(2);
            writer.WriteString("audio");
            writer.WriteBinary(bytes);
            writer.WriteString("text");
            writer.WriteString(text.GetString()!);
        }
    }

    private static void WriteJson(ref MessagePackWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteMapHeader(value.EnumerateObject().Count());

                foreach (var field in value.EnumerateObject())
                {
                    writer.WriteString(field.Name);
                    WriteJson(ref writer, field.Value);
                }

                break;

            case JsonValueKind.Array:
                writer.WriteArrayHeader(value.GetArrayLength());

                foreach (var item in value.EnumerateArray())
                    WriteJson(ref writer, item);

                break;

            case JsonValueKind.String:
                writer.WriteString(value.GetString()!);
                break;

            case JsonValueKind.True:
                writer.WriteBoolean(true);
                break;

            case JsonValueKind.False:
                writer.WriteBoolean(false);
                break;

            case JsonValueKind.Number:
                if (value.TryGetInt64(out var number))
                    writer.WriteInt64(number);
                else
                    writer.WriteDouble(value.GetDouble());

                break;

            default:
                writer.WriteNil();
                break;
        }
    }
}