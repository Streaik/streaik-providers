using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

internal static class ProviderModelJson
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerOptions.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { IgnoreUpstreamTags } }
    };

    internal static long? ReadCreated(JsonElement model) => ReadTimestamp(MediaHttp.Property(model, "created"))
        ?? ReadTimestamp(MediaHttp.Property(model, "created_at"));

    internal static int? ReadInt32(JsonElement model, string name)
        => MediaHttp.Property(model, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number)
            ? number : null;

    // Fallback for catalogs that don't report output modality on every model.
    internal static bool IsCommonVideoSlug(string model)
    {
        var slug = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return slug.StartsWith("kling", StringComparison.Ordinal) || slug.StartsWith("sora", StringComparison.Ordinal)
            || slug.StartsWith("veo-", StringComparison.Ordinal) || slug.StartsWith("veo3", StringComparison.Ordinal)
            || slug.StartsWith("seedance", StringComparison.Ordinal) || slug.StartsWith("wan-", StringComparison.Ordinal)
            || slug.StartsWith("wan2", StringComparison.Ordinal) || slug.StartsWith("wan3", StringComparison.Ordinal)
            || slug.StartsWith("hailuo", StringComparison.Ordinal) || slug.StartsWith("pixverse", StringComparison.Ordinal)
            || slug.StartsWith("runway", StringComparison.Ordinal) || slug.Contains("-video", StringComparison.Ordinal);
    }

    private static long? ReadTimestamp(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt64(out var seconds) => seconds,
        JsonValueKind.String when value.TryGetDateTimeOffset(out var timestamp) => timestamp.ToUnixTimeSeconds(),
        _ => null
    };

    private static void IgnoreUpstreamTags(JsonTypeInfo type)
    {
        // The shared model contract still writes Streaik tags. Ignore the upstream field entirely,
        // including values that are not a string array, without changing the rest of the model.
        if (type.Type == typeof(Model) && type.Properties.FirstOrDefault(property => property.Name == "tags") is { } tags)
            type.Properties.Remove(tags);
    }
}
