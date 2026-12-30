using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class NativeMediaOptions
{
    private static readonly HashSet<string> TransportFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "providerOptions", "providerMetadata", "authorization", "api-key", "api_key", "apiKey", "x-api-key", "headers"
    };

    internal static Dictionary<string, JsonElement> ReadScoped(string id, IReadOnlyDictionary<string, JsonElement>? options,
        IReadOnlySet<string> reserved)
        => Read(id, options?.TryGetValue(id, out var native) == true ? new Dictionary<string, JsonElement> { [id] = native } : null, reserved);

    internal static Dictionary<string, JsonElement> ReadFlat(string id, IReadOnlyDictionary<string, JsonElement>? options,
        IReadOnlySet<string> reserved)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (options is not null)
            foreach (var (name, value) in options)
                if (CanForward(id, reserved, name)) result[name] = value;
        return result;
    }

    private static bool CanForward(string id, IReadOnlySet<string> reserved, string name)
        => !TransportFields.Contains(name) && !reserved.Contains(name) && !name.Equals(id, StringComparison.OrdinalIgnoreCase);

    internal static Dictionary<string, JsonElement> Read(string id, IReadOnlyDictionary<string, JsonElement>? options,
        IReadOnlySet<string> reserved, bool legacyMetadata = false)
    {
        var result = ReadFlat(id, options, reserved);
        if (legacyMetadata) MergeEnvelope("providerMetadata");
        if (options?.TryGetValue(id, out var scoped) == true) Merge(scoped);
        MergeEnvelope("providerOptions");
        return result;

        void MergeEnvelope(string name)
        {
            if (options?.TryGetValue(name, out var envelope) != true) return;
            if (envelope.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"{name} must be an object.");
            if (envelope.TryGetProperty(id, out var native)) Merge(native);
        }

        void Merge(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"{id} options must be an object.");
            foreach (var property in value.EnumerateObject())
                if (CanForward(id, reserved, property.Name)) result[property.Name] = property.Value;
        }
    }

    internal static void Set<T>(Dictionary<string, JsonElement> payload, string name, T value)
    {
        foreach (var alias in payload.Keys.Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(alias);
        payload[name] = JsonSerializer.SerializeToElement(value, Json);
    }

    internal static string? StringOption(IReadOnlyDictionary<string, JsonElement> options, string name)
        => options.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static Dictionary<string, JsonElement> Metadata<T>(string id, T value)
        => new() { [id] = JsonSerializer.SerializeToElement(value, Json) };

    // Keep the native structure intact, except for credentials and private asset URLs.
    internal static JsonElement SafeResult(JsonElement result, string key, string? assetUrl = null)
    {
        var assets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (assetUrl is not null && Uri.TryCreate(assetUrl, UriKind.Absolute, out var uri) && (uri.Query.Length > 0 || uri.Fragment.Length > 0))
            assets[assetUrl] = uri.GetLeftPart(UriPartial.Path);
        return SafeResultCore(result, key, assets);
    }

    internal static JsonElement SafeMediaResult(JsonElement result, string key, IEnumerable<string> assets)
    {
        var privateAssets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var asset in assets.Where(asset => !string.IsNullOrEmpty(asset)))
            if (Uri.TryCreate(asset, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
            {
                if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
                    privateAssets[asset] = uri.UserInfo.Length > 0 ? "[redacted]" : uri.GetLeftPart(UriPartial.Path);
            }
            else privateAssets[asset] = "[inline media]";
        return SafeResultCore(result, key, privateAssets);
    }

    private static JsonElement SafeResultCore(JsonElement result, string key, Dictionary<string, string> privateAssets)
    {
        var copy = Rewrite(Copy(result));
        return JsonSerializer.SerializeToElement(copy, Json);

        JsonNode? Rewrite(JsonNode? node)
        {
            if (node is JsonObject obj)
                foreach (var (name, value) in obj.ToArray())
                {
                    var canonical = name.Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
                    if (canonical is "authorization" or "apikey" or "xapikey" or "accesstoken" or "clientsecret" or "webhooksecret" or "setcookie" or "signedurl"
                        || ProviderErrorText.IsCredentialHeader(name)) obj.Remove(name);
                    else
                    {
                        var replacement = Rewrite(value);
                        if (!ReferenceEquals(value, replacement)) obj[name] = replacement;
                    }
                }
            else if (node is JsonArray array)
                for (var index = 0; index < array.Count; index++)
                {
                    var value = array[index];
                    var replacement = Rewrite(value);
                    if (!ReferenceEquals(value, replacement)) array[index] = replacement;
                }
            else if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text))
            {
                if (text == key || key.Length >= 8 && text.Contains(key, StringComparison.Ordinal)) return JsonValue.Create("[redacted]");
                if (privateAssets.TryGetValue(text, out var replacement)) return JsonValue.Create(replacement);
                var safeText = text;
                foreach (var (asset, safe) in privateAssets)
                    safeText = safeText.Replace(asset, safe, StringComparison.Ordinal);
                if (!ReferenceEquals(text, safeText)) return JsonValue.Create(safeText);
            }
            return node;
        }
    }

    internal static JsonElement CompletedImage(OpenAIImagesResponse result, bool edit)
    {
        if (result.Data is not [{ B64Json: { Length: > 0 } image }])
            throw new JsonException("Image streaming requires a single base64 output.");
        return CompletedImage(result, edit, image);
    }

    internal static JsonElement CompletedImage(OpenAIImagesResponse result, bool edit, string image)
    {
        OpenAIImageStreamEventBase completed = edit
            ? new OpenAIImageEditCompleted { B64Json = image, Usage = result.Usage }
            : new OpenAIImageGenerationCompleted { B64Json = image, Usage = result.Usage };
        completed.CreatedAt = result.Created;
        completed.OutputFormat = result.OutputFormat;
        completed.Background = result.Background;
        completed.Quality = result.Quality;
        completed.Size = result.Size;
        var wire = (JsonObject)JsonSerializer.SerializeToNode(completed, completed.GetType(), Json)!;
        if (result.Usage is null && ImageProviderUsage.Get(result) is { ValueKind: JsonValueKind.Object } usage)
            wire["usage"] = Copy(usage);
        if (result.AdditionalProperties?.TryGetValue("providerMetadata", out var metadata) == true)
            wire["providerMetadata"] = Copy(metadata);
        return JsonSerializer.SerializeToElement(wire, Json);
    }
}
