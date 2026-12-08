using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ClawHub;

public static class ClawHubRegistration
{
    public static IServiceCollection AddClawHub(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ClawHubProvider.Id, "https://clawhub.ai/api/v1/");
        PublicMediaDelivery.AddClient(services, ClawHubProvider.Delivery);
        services.AddMemoryCache();
        return services.AddProvider<ClawHubProvider>(ClawHubProvider.Id);
    }
}

internal sealed class ClawHubProvider(IHttpClientFactory clients, IMemoryCache cache) : ISkillReadProvider
{
    internal const string Id = "clawhub";
    internal const string Delivery = "clawhub-delivery";
    private const int MaxVersionPages = 100;
    private static readonly string[] Sorts = ["trending", "stars", "downloads"];

    public async IAsyncEnumerable<ProviderSkill> ListSkillsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var skill in await CatalogAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            yield return skill;
        }
    }

    public async IAsyncEnumerable<ProviderSkillVersion> ListSkillVersionsAsync(string skillId, [EnumeratorCancellation] CancellationToken ct)
    {
        var skill = await RequireCuratedSkillAsync(skillId, ct);
        var versions = await cache.GetOrCreateAsync((Id, "versions", skill.Id), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);
            return await FetchVersionsAsync(skill.Id, ct);
        });
        foreach (var version in versions!)
        {
            ct.ThrowIfCancellationRequested();
            yield return version;
        }
    }

    public async Task<byte[]> DownloadSkillAsync(string skillId, string? version, CancellationToken ct)
    {
        var skill = await RequireCuratedSkillAsync(skillId, ct);
        var selectedVersion = version ?? skill.LatestVersion ?? "1";
        if (!ValidSegment(selectedVersion)) throw new ProviderRequestException("Invalid ClawHub skill version.");
        using var client = clients.CreateClient(Id);
        using var delivery = clients.CreateClient(Delivery);
        var uri = new Uri(client.BaseAddress!, $"download?slug={Uri.EscapeDataString(skill.Id)}&version={Uri.EscapeDataString(selectedVersion)}");
        for (var redirect = 0; redirect <= 3; redirect++)
        {
            using var response = await GetAsync(redirect == 0 ? client : delivery, uri, allowRedirect: true, ct);
            if (IsRedirect(response.StatusCode))
            {
                if (response.Headers.Location is not { } location) throw new IOException("ClawHub returned an invalid archive redirect.");
                uri = PublicMediaDelivery.RequirePublicHttpsUri(new Uri(uri, location).AbsoluteUri);
                continue;
            }
            if (response.Content.Headers.ContentLength > SkillArchiveLimits.MaxBytes)
                throw new ProviderRequestException("ClawHub skill archive exceeds the download limit.", 413);
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[32 * 1024];
            while (await input.ReadAsync(chunk, ct) is > 0 and var count)
            {
                if (buffer.Length + count > SkillArchiveLimits.MaxBytes) throw new ProviderRequestException("ClawHub skill archive exceeds the download limit.", 413);
                buffer.Write(chunk, 0, count);
            }
            if (buffer.Length == 0) throw new IOException("ClawHub returned an empty skill archive.");
            return buffer.ToArray();
        }
        throw new IOException("ClawHub returned too many archive redirects.");
    }

    private async Task<ProviderSkill> RequireCuratedSkillAsync(string skillId, CancellationToken ct)
    {
        if (!ValidSegment(skillId)) throw new ProviderRequestException("Invalid ClawHub skill id.");
        return (await CatalogAsync(ct)).FirstOrDefault(skill => skill.Id.Equals(skillId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ProviderRequestException("Skill not found in the curated ClawHub catalog.", 404);
    }

    private async Task<ProviderSkill[]> CatalogAsync(CancellationToken ct)
        => (await cache.GetOrCreateAsync((Id, "catalog"), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(20);
            using var client = clients.CreateClient(Id);
            var skills = new Dictionary<string, ProviderSkill>(StringComparer.OrdinalIgnoreCase);
            foreach (var sort in Sorts)
            {
                var page = await ReadJsonAsync(client, $"skills?limit=100&sort={sort}&nonSuspiciousOnly=true", ct);
                foreach (var item in Array(Property(page, "items")))
                {
                    if (String(item, "slug") is not { } slug || !ValidSegment(slug)
                        || Property(item, "isSuspicious").ValueKind == JsonValueKind.True) continue;
                    var version = Latest(item) ?? "1";
                    skills.TryAdd(slug, new(slug, String(item, "displayName") ?? slug, String(item, "summary") ?? "",
                        Created(item), version, version));
                }
            }
            return skills.Values.ToArray();
        }))!;

    private async Task<ProviderSkillVersion[]> FetchVersionsAsync(string slug, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var path = $"skills/{Uri.EscapeDataString(slug)}";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var versions = new Dictionary<string, ProviderSkillVersion>(StringComparer.OrdinalIgnoreCase);
        string? cursor = null;
        for (var number = 0; number < MaxVersionPages; number++)
        {
            var page = await ReadJsonAsync(client, $"{path}/versions?limit=100" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), ct);
            foreach (var item in Array(Property(page, "items")))
                if (String(item, "version") is { } version && ValidSegment(version))
                    versions.TryAdd(version, new($"{Id}/{slug}:{version}", slug, String(item, "changelog") ?? "", Created(item), slug, version));
            cursor = String(page, "nextCursor");
            if (string.IsNullOrWhiteSpace(cursor))
            {
                if (versions.Count > 0) return versions.Values.ToArray();
                var raw = await ReadJsonAsync(client, path, ct);
                var detail = Property(raw, "skill") is { ValueKind: JsonValueKind.Object } skill ? skill : raw;
                var latest = Property(raw, "latestVersion") is { ValueKind: JsonValueKind.Object } envelopeVersion
                    ? envelopeVersion : Property(detail, "latestVersion");
                var selected = String(latest, "version") ?? Latest(detail);
                return selected is not null && ValidSegment(selected) ? [new($"{Id}/{slug}:{selected}", String(detail, "displayName") ?? slug,
                    String(latest, "changelog") ?? String(detail, "summary") ?? "", Created(latest) ?? Created(detail, "updatedAt") ?? Created(detail), slug, selected)] : [];
            }
            if (cursor.Length > 4096 || !seen.Add(cursor)) throw new JsonException("ClawHub returned an invalid version pagination cursor.");
        }
        throw new JsonException("ClawHub version listing exceeded the page limit.");
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await GetAsync(client, new Uri(client.BaseAddress!, path), allowRedirect: false, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri uri, bool allowRedirect, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            HttpResponseMessage response;
            try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (Exception ex) when (attempt < 4 && !ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                continue;
            }
            if (response.IsSuccessStatusCode || allowRedirect && IsRedirect(response.StatusCode)) return response;
            using (response)
            {
                var code = (int)response.StatusCode;
                if (attempt >= 4 || code is not (408 or 429 or >= 500 and <= 599))
                    throw new ProviderRequestException($"ClawHub request failed ({code}).", code is 404 or 429 ? code : 502);
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(attempt);
                // Release the response before waiting for the next attempt.
                response.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 0, 30)), ct);
            }
        }
    }

    private static bool IsRedirect(HttpStatusCode code) => (int)code is 301 or 302 or 303 or 307 or 308;
    private static bool ValidSegment(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && value is not ("." or "..")
        && !value.Any(ch => char.IsControl(ch) || ch is '/' or '\\' or '%');
    private static string? Latest(JsonElement item) => String(Property(item, "latestVersion"), "version") ?? String(Property(item, "tags"), "latest");
    private static long? Created(JsonElement item, string field = "createdAt") => Property(item, field) is { ValueKind: JsonValueKind.Number } stamp
        && stamp.TryGetInt64(out var ms) && ms >= 0 ? ms / 1000 : null;
}
