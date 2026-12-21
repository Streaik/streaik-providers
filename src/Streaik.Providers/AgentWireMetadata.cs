using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class AgentWireMetadata
{
    internal static Dictionary<string, JsonElement> ScopedOptions(ResponseRequest request, string provider, IReadOnlySet<string> reserved)
        => NativeMediaOptions.Read(provider, request.AdditionalProperties?.Where(pair => pair.Key == provider || pair.Key == "providerOptions")
            .ToDictionary(), reserved);

    internal static string? Continuation(ResponseRequest request, string provider, string tool, string prefix, string field)
        => String(Receipt(request, provider, tool, prefix, field), field);

    internal static JsonElement Receipt(ResponseRequest request, string provider, string tool, string prefix, string field)
    {
        foreach (var item in (request.Input?.Items ?? []).Reverse())
        {
            var receipt = item switch
            {
                ResponseMcpCallItem { Name: var name, ServerLabel: var label, Id: { } id, Output: { } data }
                    when name == tool && label == provider && id.StartsWith(prefix, StringComparison.Ordinal) => data,
                ResponseFunctionCallOutputItem { CallId: { } id } output when id.StartsWith(prefix, StringComparison.Ordinal)
                    => Property(JsonSerializer.SerializeToElement<ResponseInputItem>(output, ResponseJson.Default), "output"),
                _ => default
            };
            if (receipt.ValueKind == JsonValueKind.String)
            {
                try { receipt = JsonSerializer.Deserialize<JsonElement>(receipt.GetString()!); }
                catch (JsonException) { continue; }
            }
            if (String(receipt, field) is { Length: > 0 }) return receipt;
        }
        return default;
    }

    internal static ResponseMcpCallItem Activity(string provider, string id, string name, JsonElement output,
        object? input = null, bool failed = false) => new()
    {
        Id = id, ServerLabel = provider, Name = name, Arguments = JsonSerializer.Serialize(input ?? new { }, Json),
        Output = failed ? null : output, Error = failed ? output : null, Status = failed ? "failed" : "completed"
    };

    internal static JsonElement InlineFile(string provider, string data, string mime, JsonElement details)
    {
        var uri = $"streaik://{provider}/artifact/{Guid.NewGuid():N}";
        object item = mime switch
        {
            "image/png" or "image/jpeg" or "image/gif" or "image/webp" => new { type = "image", data, mimeType = mime },
            _ when mime.StartsWith("audio/", StringComparison.Ordinal) => new { type = "audio", data, mimeType = mime },
            _ => new { type = "resource", resource = new { uri, mimeType = mime, blob = data } }
        };
        return JsonSerializer.SerializeToElement(new { content = new[] { item }, structuredContent = details }, Json);
    }

    // Keep unknown fields and their JSON types, but do not return provider credentials or environment secrets.
    internal static JsonElement Safe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => JsonSerializer.SerializeToElement(value.EnumerateObject().Where(field => !Sensitive(field.Name))
            .ToDictionary(field => field.Name, field => Safe(field.Value), StringComparer.Ordinal), Json),
        JsonValueKind.Array => JsonSerializer.SerializeToElement(value.EnumerateArray().Select(Safe), Json),
        _ => value.ValueKind == JsonValueKind.Undefined ? JsonSerializer.SerializeToElement<object?>(null) : value
    };

    private static bool Sensitive(string name) => name.Replace("_", "").Replace("-", "").ToLowerInvariant() is
        "authorization" or "apikey" or "xapikey" or "providerapikey" or "accesstoken" or "refreshtoken" or "password" or "secret" or "secrets" or "env";

    // Keep a possible credential prefix out of live deltas until it is complete or ruled out.
    internal static string VisibleText(string text, string credential, bool final = false)
    {
        var visible = text.Replace(credential, "[redacted]", StringComparison.Ordinal);
        if (!final)
            for (var n = Math.Min(visible.Length, credential.Length - 1); n > 0; n--)
                if (visible.AsSpan(visible.Length - n).SequenceEqual(credential.AsSpan(0, n))) return visible[..^n];
        return visible;
    }
}
