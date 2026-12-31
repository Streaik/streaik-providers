using System.Text.Json;

namespace Streaik.Providers;

internal static class NativeOptionsPayload
{
    internal static void IncludeUsage(Dictionary<string, JsonElement> body)
    {
        var options = body.GetValueOrDefault("stream_options");
        if (options.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            NativeMediaOptions.Set(body, "stream_options", new { include_usage = true });
        else if (options.ValueKind == JsonValueKind.Object && !options.TryGetProperty("include_usage", out _))
        {
            var fields = options.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            NativeMediaOptions.Set(fields, "include_usage", true);
            NativeMediaOptions.Set(body, "stream_options", fields);
        }
    }

    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "stream", "store", "background", "previous_response_id", "conversation", "input", "messages",
        "authorization", "api-key", "api_key", "apiKey", "x-api-key", "headers"
    };

    public static Dictionary<string, JsonElement> Build<T>(T request, string provider, JsonSerializerOptions json, bool? stream = null,
        bool mediaOptions = false, bool legacyMetadata = false, IReadOnlySet<string>? scopedOverrides = null)
    {
        var source = JsonSerializer.SerializeToElement(request, json);
        var typed = json.GetTypeInfo(typeof(T)).Properties.Where(property => !property.IsExtensionData)
            .Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        var reserved = new HashSet<string>(typed, StringComparer.OrdinalIgnoreCase);
        reserved.UnionWith(Controls);
        reserved.Add(provider);
        var body = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        Dictionary<string, JsonElement>? overrides = scopedOverrides is null ? null : new(StringComparer.Ordinal);
        if (mediaOptions || legacyMetadata)
        {
            reserved.Add("providerOptions");
            reserved.Add("providerMetadata");
            if (legacyMetadata) MergeEnvelope("providerMetadata");
            MergeEnvelope("providerOptions");

            void MergeEnvelope(string name)
            {
                if (!source.TryGetProperty(name, out var envelope)) return;
                if (envelope.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"{name} must be an object.");
                if (envelope.TryGetProperty(provider, out var native)) Merge(native);
            }
        }
        if (source.TryGetProperty(provider, out var options)) Merge(options);
        foreach (var property in source.EnumerateObject())
            if (typed.Contains(property.Name) || !reserved.Contains(property.Name)) body[property.Name] = property.Value;
        if (overrides is not null)
            foreach (var (name, value) in overrides) body[name] = value;
        if (stream is { } enabled) body["stream"] = JsonSerializer.SerializeToElement(enabled);
        return body;

        void Merge(JsonElement options)
        {
            if (options.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"{provider} options must be an object.");
            foreach (var property in options.EnumerateObject())
                if (scopedOverrides?.Contains(property.Name) == true && !Controls.Contains(property.Name))
                    overrides![property.Name] = property.Value;
                else if (!reserved.Contains(property.Name)) body[property.Name] = property.Value;
        }
    }
}
