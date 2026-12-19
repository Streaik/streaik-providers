using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

/// <summary>Provider-specific image response details kept outside the serialized OpenAI image response.</summary>
public static class ImageProviderUsage
{
    private sealed record Usage(JsonElement Value, JsonElement Body = default, Dictionary<string, string>? Headers = null);
    private static readonly ConditionalWeakTable<OpenAIImagesResponse, Usage> Data = new();

    internal static OpenAIImagesResponse Read(JsonElement body, JsonSerializerOptions json)
    {
        var response = body.Deserialize<OpenAIImagesResponse>(json) ?? throw new JsonException("Missing image response.");
        if (body.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            Data.Add(response, new(usage));
        return response;
    }

    public static JsonElement Get(OpenAIImagesResponse response)
        => Data.TryGetValue(response, out var usage) ? usage.Value : default;

    internal static OpenAIImagesResponse Capture(OpenAIImagesResponse response, JsonElement body,
        Dictionary<string, string> headers, JsonElement usage)
    {
        Data.Add(response, new(usage, body, headers));
        return response;
    }

    internal static (JsonElement Body, Dictionary<string, string>? Headers) Details(OpenAIImagesResponse response)
        => Data.TryGetValue(response, out var capture)
            ? (capture.Body, capture.Headers)
            : default;
}
