using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AIgatewayProvider
{
    private static JsonObject CleanMedia(JsonElement body, string key, IReadOnlyList<string>? deliveryUrls = null)
    {
        var copy = Copy(body) as JsonObject ?? throw new JsonException("Expected an AIgateway JSON object.");
        Clean(copy);
        return copy;

        void Clean(JsonNode? node)
        {
            if (node is JsonObject obj)
                foreach (var (name, value) in obj.ToArray())
                {
                    var field = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
                    if (field is "authorization" or "apikey" or "xapikey" or "accesstoken" or "clientsecret" or "setcookie"
                        or "fileurl" or "signedurl" or "b64json" || Sensitive(value)) obj.Remove(name);
                    else Clean(value);
                }
            else if (node is JsonArray array)
                for (var index = 0; index < array.Count; index++)
                {
                    if (Sensitive(array[index])) array[index] = null;
                    else Clean(array[index]);
                }
        }

        bool Sensitive(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text)
            && (text == key || key.Length >= 8 && text.Contains(key, StringComparison.Ordinal)
                || deliveryUrls?.Any(url => url.Length > 0 && text.Contains(url, StringComparison.Ordinal)) == true);
    }
}
