using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SonioxProvider
{
    private const string InteractionSocket = "wss://interactions-rt.soniox.com/v1/interactions-websocket?interaction_id=";

    private static bool IsInteractionModel(string model) => model == "omnio-v1";

    private static async Task<JsonElement> InteractionModelsAsync(HttpClient client, string key, CancellationToken ct)
    {
        // Speech-only projects can lack access to Interactions. Keep their existing catalog intact.
        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/interaction-models");
        request.Headers.Authorization = new("Bearer", key);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) return default;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
    }

    private async Task<RealtimeTokenResponse> CreateInteractionTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var payload = RealtimeOptions.Read(request, Id);
        foreach (var field in new[] { "type", "api_key", "temp_api_key", "ws_url", "interaction_id" }) payload.Remove(field);
        payload["model"] = model;
        payload["transport"] = "websocket";
        payload["voice"] ??= "Emma";
        payload["instructions"] ??= "You are a helpful voice assistant. Reply naturally and concisely.";
        payload["typing_enabled"] ??= true;

        using var client = clients.CreateClient(Id);
        var key = ApiKey();
        using var create = NativeHttp.Post("v1/interactions", payload, NativeHttp.Bearer(key), headers, Json, "application/json");
        // Send the flat REST body with Content-Length; Soniox reported a missing body with chunked transfer.
        await create.Content!.LoadIntoBufferAsync(ct);
        using var response = await NativeHttp.SendAsync(client, create, ct, error => InteractionError(error, payload));
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var token = RealtimeOptions.Required(raw, "temp_api_key", key);
        var url = String(raw, "ws_url");
        if (String(raw, "model") != model || !Guid.TryParseExact(String(raw, "interaction_id"), "D", out var id)
            || url is null || url.Length != InteractionSocket.Length + 36 || !url.StartsWith(InteractionSocket, StringComparison.Ordinal)
            || !Guid.TryParseExact(url[InteractionSocket.Length..], "D", out var urlId) || urlId != id
            || token.Length > 4096 || token == "soniox-api-key" || token.Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c))
            || RealtimeOptions.ReadDate(String(raw, "expires_at")) is not { } expiry || expiry.ToUnixTimeSeconds() <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new JsonException("Unexpected Soniox Omnio interaction credential.");
        return new() { Token = token, Url = url, ExpiresAt = expiry.ToUnixTimeSeconds() };
    }

    private static string? InteractionError(JsonElement error, JsonObject payload)
    {
        // Soniox can echo an invalid tool header value in a validation message. NativeHttp
        // handles credentials in the HTTP headers separately, including the project API key.
        var credentials = payload["tools"] is JsonArray tools
            ? tools.OfType<JsonObject>().Select(tool => tool["headers"]).OfType<JsonObject>()
                .SelectMany(headers => headers).Select(header => header.Value).OfType<JsonValue>()
                .Select(value => value.TryGetValue<string>(out var text) ? text : null).OfType<string>()
                .SelectMany(ProviderErrorText.CredentialValues).ToArray()
            : [];
        var kind = Identifier(error, "error_type", 64);
        var requestId = Identifier(error, "request_id", 128);
        var fields = new List<string>();
        var omitted = false;
        if (kind == "invalid_request")
            foreach (var item in Array(Property(error, "validation_errors")))
            {
                var location = Identifier(item, "location", 96, isPath: true);
                if (location is null) continue;
                var detail = Safe(ProviderErrorText.Message(item), 220) ?? Identifier(item, "error_type", 64) ?? "Invalid value.";
                if (fields.Count == 5) { omitted = true; break; }
                fields.Add($"{location}: {detail}");
            }

        var summary = fields.Count > 0 ? string.Join("; ", fields) : Safe(ProviderErrorText.FromJson(error), 512);
        if (summary is null && kind is null && requestId is null) return null;
        var label = kind is null ? "Soniox Omnio" : $"Soniox Omnio ({kind})";
        return $"{label}: {summary ?? "The upstream provider rejected the request."}"
            + (omitted ? "; additional fields were rejected." : "")
            + (requestId is null ? "" : $" (Soniox request ID: {requestId})");

        string? Safe(string? text, int max) => ProviderErrorText.Sanitize(text?.Trim(), credentials) is { } safe
            && safe.Length <= max ? safe : null;

        string? Identifier(JsonElement value, string name, int max, bool isPath = false) =>
            ProviderErrorText.ReadString(Property(value, name)) is { } text && text.Length <= max
            && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' || isPath && c is '[' or ']' or '/' or '$' or ':')
                ? Safe(text, max) : null;
    }
}
