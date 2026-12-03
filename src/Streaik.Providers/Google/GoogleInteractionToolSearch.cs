using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Interactions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GoogleGeminiProvider
{
    internal static InteractionToolSearchTool? InteractionSearch(JsonElement? options)
    {
        InteractionToolSearchTool? search = null;
        if (options is not { ValueKind: JsonValueKind.Object } native) return null;
        foreach (var property in native.EnumerateObject())
        {
            if (!property.Name.Equals("tools", StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind != JsonValueKind.Array)
                throw new ProviderRequestException("Google chat tools must be an array.");
            foreach (var tool in property.Value.EnumerateArray())
            {
                if (String(tool, "type") != "tool_search") continue;
                if (search is not null) throw new ProviderRequestException("Only one Google tool search is allowed.", 422);
                var execution = String(tool, "execution");
                var name = String(tool, "name");
                var description = String(tool, "description");
                var parameters = Property(tool, "parameters");
                if (execution == "client")
                {
                    if (name is not { Length: > 0 and <= 64 } || !(char.IsAsciiLetter(name[0]) || name[0] == '_')
                        || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':'))
                        || string.IsNullOrWhiteSpace(description)
                        || parameters.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
                        throw new ProviderRequestException("Google client tool search requires a valid name, description, and optional object schema.", 422);
                }
                else if ((execution != "server" && Property(tool, "execution").ValueKind != JsonValueKind.Undefined)
                    || tool.TryGetProperty("name", out _) || tool.TryGetProperty("description", out _) || tool.TryGetProperty("parameters", out _))
                    throw new ProviderRequestException("Google Hosted tool search accepts only server execution and no function fields.", 422);
                search = tool.Deserialize<InteractionToolSearchTool>(InteractionJson.Default)!;
            }
        }
        return search;
    }

    private static JsonArray? SearchResult(JsonElement content, IReadOnlyDictionary<string, JsonObject> catalog)
    {
        // Only ordinary request tools can be retrieved; never trust schemas echoed in a search output.
        // Errors and denials remain text results rather than being treated as tool declarations.
        if (content.ValueKind != JsonValueKind.String || content.GetString() is not { } text) return null;
        try
        {
            using var result = JsonDocument.Parse(text);
            if (result.RootElement.ValueKind != JsonValueKind.Array) return null;
            var matches = new JsonArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tool in result.RootElement.EnumerateArray())
            {
                if (matches.Count == 10) break;
                if (String(tool, "type") == "function" && String(tool, "name") is { } name
                    && catalog.TryGetValue(name, out var declaration) && seen.Add(name))
                    matches.Add(declaration.DeepClone());
            }
            return matches;
        }
        catch (JsonException) { return null; }
    }
}
