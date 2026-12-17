using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GoogleGeminiProvider
{
    private async Task<RealtimeTokenResponse> CreateLiveInteractionTokenAsync(string model, RealtimeTokenRequest request, CancellationToken ct)
    {
        var body = RealtimeOptions.Read(request, "google");
        if (body["store"] is { } store && store.GetValueKind() != JsonValueKind.False || body.ContainsKey("previous_interaction_id") ||
            body.ContainsKey("stream") || body.ContainsKey("bidiGenerateContentSetup"))
            throw new ProviderRequestException("Use stateless Gemini Live Interactions setup options.");
        if (body["input"] is not null && (body["input_mode"] is not JsonValue mode || !mode.TryGetValue<string>(out var value) || value != "silent"))
            throw new ProviderRequestException("Gemini Live history requires input_mode: silent.");
        body["model"] = model;
        body["store"] = false;

        using var created = await SendGoogleAsync(HttpMethod.Post, InteractionsPath, ct, JsonContent.Create(body), revision: false);
        var interaction = await NativeHttp.ReadAsync<JsonElement>(created, Json, ct);
        var id = ResourceId(String(interaction, "id") ?? throw new JsonException("Google did not return an interaction ID."));
        var path = $"{InteractionsPath}/{id}";
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddMinutes(30);
            using var minted = await SendGoogleAsync(HttpMethod.Post, $"{path}/auth_tokens", ct,
                JsonContent.Create(new { expire_time = deadline }), revision: false);
            var result = await NativeHttp.ReadAsync<JsonElement>(minted, Json, ct);
            var token = RealtimeOptions.Required(result, "auth_token", ApiKey());
            if (!token.StartsWith("auth_tokens/", StringComparison.Ordinal) || token.Length != 76 ||
                !token[12..].All(char.IsAsciiHexDigit))
                throw new JsonException("Google did not return a scoped interaction token.");
            return new() { Token = token, Url = $"https://generativelanguage.googleapis.com/{path}",
                ExpiresAt = (RealtimeOptions.ReadDate(String(result, "expires_at")) ?? deadline).ToUnixTimeSeconds() };
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { using var deleted = await SendGoogleAsync(HttpMethod.Delete, path, cleanup.Token, revision: false); }
            catch (Exception) { _logger.LogWarning("Could not remove an unused Google Live interaction after token issuance failed."); }
            throw;
        }
    }
}
