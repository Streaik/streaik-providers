using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
        var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, "v1/interactions", JsonContent.Create(payload, options: Json),
            "Bearer", key, headers, ct);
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
}
