using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AbacusAI;

internal sealed partial class AbacusAIProvider
{
    private const int MediaLimit = 32 * 1024 * 1024;
    private const string MediaPath = "chat/completions";
    private static readonly HashSet<string> MediaFields = new(StringComparer.OrdinalIgnoreCase)
    { "model", "messages", "input", "stream", "store", "modalities", "tools", "tool_choice" };

    private static JsonObject MediaPayload(string model, object messages) => new()
    {
        ["model"] = model, ["messages"] = JsonSerializer.SerializeToNode(messages, Json), ["stream"] = false
    };

    private static JsonObject MediaOptions(IReadOnlyDictionary<string, JsonElement>? options, params string[] handled)
        => ToObject(NativeMediaOptions.Read(Id, options, new HashSet<string>(MediaFields.Concat(handled), StringComparer.OrdinalIgnoreCase)));

    private static void Merge(JsonObject target, JsonObject options)
    {
        foreach (var (name, value) in options)
            if (value is JsonObject nested && target[name] is JsonObject current) Merge(current, nested);
            else target[name] = value?.DeepClone();
    }

    private async Task<(JsonElement Body, Dictionary<string, string> Headers)> SendMediaAsync(JsonObject payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, MediaPath, payload, Bearer(ApiKey()), headers, Json, ct);
        CheckMediaError(body);
        return (body, NativeHttp.SafeResponseMetadataHeaders(upstream)
            .ToDictionary(header => header.Key, header => header.Value!, StringComparer.OrdinalIgnoreCase));
    }

    private static void CheckMediaError(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || Property(body, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new JsonException("AbacusAI returned an invalid media response.");
    }

    private static JsonElement MediaMessage(JsonElement body)
    {
        var choice = Array(Property(body, "choices")).FirstOrDefault();
        var message = Property(choice, "message");
        if (message.ValueKind != JsonValueKind.Object || String(choice, "finish_reason") is not (null or "stop")
            || String(message, "refusal") is { Length: > 0 })
            throw new JsonException("AbacusAI did not complete the media request.");
        return message;
    }

    // Keep diagnostics and usage, not duplicate output bytes, private media URLs, or credential fields.
    private static JsonElement SafeMediaBody(JsonElement raw, bool includeOutputAudio = false)
        => JsonSerializer.SerializeToElement(Filter(Copy(raw), includeOutputAudio), Json);

    private static JsonNode? Filter(JsonNode? node, bool includeOutputAudio, string? parent = null)
    {
        if (node is JsonObject obj)
        {
            foreach (var (name, child) in obj.ToArray())
            {
                if (ProviderErrorText.IsCredentialHeader(name) || name is "api_key" or "apiKey"
                    || (parent == "input_audio" || parent == "audio" && !includeOutputAudio) && name == "data"
                    || parent == "image_url" && name == "url") obj.Remove(name);
                else Filter(child, includeOutputAudio, name);
            }
        }
        else if (node is JsonArray array)
            foreach (var child in array) Filter(child, includeOutputAudio, parent);
        return node;
    }

    private static Dictionary<string, JsonElement> MediaMetadata(JsonElement raw, IDictionary<string, string>? upstream = null,
        bool? emulated = null, IEnumerable<object>? warnings = null)
        => NativeMediaOptions.Metadata(Id, new { body = SafeMediaBody(raw), headers = upstream, emulated, warnings });

    private static long? Integer(JsonElement source, string name)
        => Property(source, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var result) ? result : null;

    private static int? TokenCount(JsonElement source, string name)
        => Integer(source, name) is >= 0 and <= int.MaxValue and var value ? (int)value : null;

    private static DateTime Timestamp(JsonElement source)
        => Integer(source, "created") is >= 0 and <= 253402300799L and var value ? DateTimeOffset.FromUnixTimeSeconds(value).UtcDateTime : DateTime.UtcNow;

    private static string? TextOption(JsonObject options, string name)
    {
        if (options[name] is null) return null;
        return options[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text
            : throw new ProviderRequestException($"AbacusAI {name} must be a string.");
    }

    private static byte[] Decode(string data)
    {
        if (data.Length > (MediaLimit + 2) / 3 * 4) throw new JsonException("AbacusAI returned oversized media.");
        try
        {
            var bytes = Convert.FromBase64String(data);
            return bytes.Length > 0 && bytes.Length <= MediaLimit ? bytes : throw new JsonException("Invalid AbacusAI media size.");
        }
        catch (FormatException error) { throw new JsonException("AbacusAI returned invalid base64 media.", error); }
    }
}
