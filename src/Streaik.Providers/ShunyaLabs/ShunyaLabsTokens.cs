using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ShunyaLabs;

// Radiance and Horizon share the token. Its scope is not suitable for a client lease.
internal sealed class ShunyaLabsTokens(IHttpClientFactory clients) : IDisposable
{
    internal const string Client = "shunyalabs-auth";
    private readonly MemoryCache tokens = new(new MemoryCacheOptions { SizeLimit = 1024 });
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private async Task<string> GetAsync(string key, string? rejected, CancellationToken ct)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var cacheKey = Convert.ToHexString(digest);
        if (tokens.TryGetValue<string>(cacheKey, out var cached) && cached is not null && cached != rejected) return cached;
        var gate = gates[digest[0] % gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (tokens.TryGetValue<string>(cacheKey, out cached) && cached is not null && cached != rejected) return cached;
            tokens.Remove(cacheKey);
            using var client = clients.CreateClient(Client);
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/auth/token");
            request.Headers.Add("api-key", key);
            request.Headers.Accept.ParseAdd("application/json");
            var started = DateTimeOffset.UtcNow;
            using var response = await NativeHttp.SendAsync(client, request, ct);
            var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            var token = String(body, "token");
            if (string.IsNullOrWhiteSpace(token) || token == key || token.Any(char.IsWhiteSpace))
                throw new JsonException("Shunya Labs did not return an access token.");
            var ttl = Property(body, "expires_in");
            DateTimeOffset? expires = ttl.ValueKind == JsonValueKind.Number && ttl.TryGetInt32(out var seconds) && seconds is > 0 and <= 86400
                ? started.AddSeconds(seconds) : null;
            if (DateTimeOffset.TryParse(String(body, "expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var absolute)
                && (expires is null || absolute < expires)) expires = absolute;
            var now = DateTimeOffset.UtcNow;
            if (expires is null || expires <= now) throw new JsonException("Shunya Labs returned an invalid token expiry.");
            var margin = TimeSpan.FromSeconds(Math.Min(30, (expires.Value - now).TotalSeconds / 4));
            tokens.Set(cacheKey, token, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpiration = expires.Value - margin });
            return token;
        }
        finally { gate.Release(); }
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string key,
        HttpContent content, bool replayable, CancellationToken ct)
    {
        string? rejected = null;
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetAsync(key, rejected, ct);
            using var request = new HttpRequestMessage(method, path) { Content = content };
            request.Headers.Authorization = new("Bearer", token);
            HttpResponseMessage response;
            try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
            finally { request.Content = null; } // The caller owns the content, which may be reused once.
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    rejected = token;
                    if (attempt == 0 && replayable) continue;
                    // Don't cache a token the speech API explicitly rejected. Do not copy its diagnostic.
                    var digest = SHA256.HashData(Encoding.UTF8.GetBytes(key));
                    var gate = gates[digest[0] % gates.Length];
                    await gate.WaitAsync(ct);
                    try
                    {
                        var cacheKey = Convert.ToHexString(digest);
                        if (tokens.TryGetValue<string>(cacheKey, out var cached) && cached == token) tokens.Remove(cacheKey);
                    }
                    finally { gate.Release(); }
                    response.EnsureSuccessStatusCode();
                }
                await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
                throw new HttpRequestException("Unexpected Shunya Labs response.");
            }
        }
    }

    public void Dispose()
    {
        tokens.Dispose();
        foreach (var gate in gates) gate.Dispose();
    }
}
