using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GoogleGeminiProvider
{
    private const string GenieModel = "genie-4";

    private async Task<RealtimeTokenResponse> CreateWorldTokenAsync(RealtimeTokenRequest request, CancellationToken ct)
    {
        if (RealtimeOptions.Read(request, "google").Count != 0)
            throw new ProviderRequestException("Genie uses client-side world setup and does not accept token options.");

        using var created = await SendGoogleAsync(HttpMethod.Post, InteractionsPath, ct, JsonContent.Create(new { model = GenieModel }));
        var interaction = await NativeHttp.ReadAsync<JsonElement>(created, Json, ct);
        var id = String(interaction, "id") ?? throw new JsonException("Google did not return an interaction ID.");
        var path = $"{InteractionsPath}/{ResourceId(id)}";
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
            using var minted = await SendGoogleAsync(HttpMethod.Post, $"{path}/auth_tokens", ct,
                JsonContent.Create(new { expire_time = deadline }));
            var result = await NativeHttp.ReadAsync<JsonElement>(minted, Json, ct);
            var token = RealtimeOptions.Required(result, "auth_token", ApiKey());
            if (!token.StartsWith("auth_tokens/", StringComparison.Ordinal) || token.Length is <= 12 or > 4096)
                throw new JsonException("Google did not return a scoped interaction token.");
            return new() { Token = token, Url = $"https://generativelanguage.googleapis.com/{path}",
                ExpiresAt = (RealtimeOptions.ReadDate(String(result, "expires_at")) ?? deadline).ToUnixTimeSeconds() };
        }
        catch
        {
            // The browser never received a usable interaction credential. Remove the unused interaction.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { using var deleted = await DeleteInteractionAsync(id, cleanup.Token); }
            catch (Exception) { _logger.LogWarning("Could not remove an unused Genie interaction after token issuance failed."); }
            throw;
        }
    }
}
