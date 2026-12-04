using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Streaik.Providers.Azure;

public sealed record AzureSkillObject(byte[] Bytes, string ETag);

public interface IAzureSkillStore
{
    IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken ct);
    Task<AzureSkillObject?> ReadAsync(string key, int maxBytes, CancellationToken ct);
    // A null ETag means create only. An existing ETag must match exactly.
    Task<bool> TryWriteAsync(string key, byte[] bytes, string? etag, CancellationToken ct);
    Task<bool> TryDeleteAsync(string key, string? etag, CancellationToken ct);
}

internal sealed class AzureSkills(IAzureSkillStore store, ILogger<AzureSkills> logger) :
    ISkillReadProvider, ISkillArchiveManagementProvider, IHostAuthenticatedSkillProvider
{
    private const string Prefix = "streaik-skills/v1/";
    private const int MaxVersions = 128;
    private const int MaxIndexBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private sealed record VersionEntry(int Number, string Bundle, long CreatedAt, string Name, string Description);
    private sealed record Index(long CreatedAt, int DefaultVersion, int LastNumber, VersionEntry[] Versions);

    public async IAsyncEnumerable<ProviderSkill> ListSkillsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var indexPrefix = Prefix + "index/";
        await foreach (var key in store.ListAsync(indexPrefix, ct).WithCancellation(ct))
        {
            if (!key.StartsWith(indexPrefix, StringComparison.Ordinal) || !key.EndsWith(".json", StringComparison.Ordinal)) continue;
            var id = key[indexPrefix.Length..^5];
            if (ValidId(id) && await ReadIndexAsync(id, ct) is { } entry) yield return Skill(id, entry.Value);
        }
    }

    public async IAsyncEnumerable<ProviderSkillVersion> ListSkillVersionsAsync(string skillId, [EnumeratorCancellation] CancellationToken ct)
    {
        var (index, _) = await RequireIndexAsync(skillId, ct);
        foreach (var version in index.Versions)
        {
            ct.ThrowIfCancellationRequested();
            yield return Version(skillId, version);
        }
    }

    public async Task<ProviderSkillPage<ProviderSkill>> ListSkillPageAsync(ProviderSkillQuery query, ProviderSkillScope scope, CancellationToken ct)
        => Page(await ListSkillsAsync(ct).ToListAsync(ct), x => x.Id, x => x.CreatedAt, query);

    public async Task<ProviderSkillPage<ProviderSkillVersion>> ListSkillVersionPageAsync(string skillId, ProviderSkillQuery query, ProviderSkillScope scope, CancellationToken ct)
        => Page(await ListSkillVersionsAsync(skillId, ct).ToListAsync(ct), x => x.Id, x => x.CreatedAt, query);

    public async Task<ProviderSkill> GetSkillAsync(string skillId, ProviderSkillScope scope, CancellationToken ct)
        => Skill(skillId, (await RequireIndexAsync(skillId, ct)).Value);

    public async Task<ProviderSkillVersion> GetSkillVersionAsync(string skillId, string version, ProviderSkillScope scope, CancellationToken ct)
        => Version(skillId, Resolve((await RequireIndexAsync(skillId, ct)).Value, version));

    public async Task<byte[]> DownloadSkillAsync(string skillId, string? version, CancellationToken ct)
    {
        var (index, _) = await RequireIndexAsync(skillId, ct);
        var entry = Resolve(index, version);
        var bundle = await store.ReadAsync(BundleKey(skillId, entry), SkillArchiveLimits.MaxBytes, ct);
        return bundle?.Bytes ?? throw new ProviderRequestException("Azure skill version content was not found.", 404);
    }

    public Task<byte[]> DownloadSkillAsync(string skillId, string? version, ProviderSkillScope scope, CancellationToken ct)
        => DownloadSkillAsync(skillId, version, ct);

    public async Task<ProviderSkill> CreateSkillAsync(ProviderSkillArchive archive, CancellationToken ct)
    {
        var id = $"skill_{Guid.NewGuid():N}";
        var first = await StageAsync(id, 1, archive, ct);
        var index = new Index(first.CreatedAt, 1, 1, [first]);
        await CommitAsync(id, index, null, ct);
        return Skill(id, index);
    }

    public async Task<ProviderSkillVersion> CreateSkillVersionAsync(string skillId, ProviderSkillArchive archive, bool setDefault, CancellationToken ct)
    {
        var (index, etag) = await RequireIndexAsync(skillId, ct);
        if (index.Versions.Length >= MaxVersions || index.LastNumber == int.MaxValue)
            throw new ProviderRequestException("The Azure skill has reached its version limit.", 409);
        var version = await StageAsync(skillId, index.LastNumber + 1, archive, ct);
        var next = index with { LastNumber = version.Number, Versions = [.. index.Versions, version],
            DefaultVersion = setDefault ? version.Number : index.DefaultVersion };
        await CommitAsync(skillId, next, etag, ct);
        return Version(skillId, version);
    }

    public async Task<ProviderSkill> UpdateSkillDefaultVersionAsync(string skillId, string version, ProviderSkillScope scope, CancellationToken ct)
    {
        var (index, etag) = await RequireIndexAsync(skillId, ct);
        var entry = ResolveExact(index, version);
        var next = index with { DefaultVersion = entry.Number };
        await CommitAsync(skillId, next, etag, ct);
        return Skill(skillId, next);
    }

    public async Task<DeletedSkillVersion> DeleteSkillVersionAsync(string skillId, string version, ProviderSkillScope scope, CancellationToken ct)
    {
        var (index, etag) = await RequireIndexAsync(skillId, ct);
        var entry = ResolveExact(index, version);
        if (entry.Number == index.DefaultVersion) throw new ProviderRequestException("Change the default version before deleting it, or delete the skill.", 409);
        await CommitAsync(skillId, index with { Versions = index.Versions.Where(v => v.Number != entry.Number).ToArray() }, etag, ct);
        await CleanAsync(skillId, [entry]);
        return new(VersionId(skillId, entry.Number), true, Number(entry.Number));
    }

    public async Task<DeletedSkill> DeleteSkillAsync(string skillId, ProviderSkillScope scope, CancellationToken ct)
    {
        var (index, etag) = await RequireIndexAsync(skillId, ct);
        if (!await store.TryDeleteAsync(IndexKey(skillId), etag, ct)) throw Conflict();
        await CleanAsync(skillId, index.Versions);
        return new(skillId, true);
    }

    private async Task<(Index Value, string ETag)?> ReadIndexAsync(string id, CancellationToken ct)
    {
        if (!ValidId(id)) return null;
        var file = await store.ReadAsync(IndexKey(id), MaxIndexBytes, ct);
        if (file is null) return null;
        var index = JsonSerializer.Deserialize<Index>(file.Bytes, Json);
        if (index?.Versions is not { Length: > 0 and <= MaxVersions } versions ||
            !versions.Any(v => v.Number == index.DefaultVersion) || versions.Any(v => !Guid.TryParseExact(v.Bundle, "N", out _)))
            throw new ProviderRequestException("Invalid Azure skill index.", 502);
        return (index, file.ETag);
    }

    private async Task<(Index Value, string ETag)> RequireIndexAsync(string id, CancellationToken ct)
        => await ReadIndexAsync(id, ct) ?? throw new ProviderRequestException("Azure skill was not found.", 404);

    private async Task<VersionEntry> StageAsync(string id, int number, ProviderSkillArchive archive, CancellationToken ct)
    {
        if (archive.Content.Length is 0 or > SkillArchiveLimits.MaxBytes)
            throw new ProviderRequestException("Azure skill bundle is empty or too large.", archive.Content.Length == 0 ? 400 : 413);
        if (archive.Name.Length is 0 or > 64 || archive.Description.Length is 0 or > 1024)
            throw new ProviderRequestException("Invalid Azure skill metadata.");
        var entry = new VersionEntry(number, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), archive.Name, archive.Description);
        if (!await store.TryWriteAsync(BundleKey(id, entry), archive.Content, null, ct)) throw Conflict();
        return entry;
    }

    private async Task CommitAsync(string id, Index index, string? etag, CancellationToken ct)
    {
        // A staged ZIP is never visible until this conditional commit. Do not delete it after an ambiguous commit failure.
        if (!await store.TryWriteAsync(IndexKey(id), JsonSerializer.SerializeToUtf8Bytes(index, Json), etag, ct)) throw Conflict();
    }

    private async Task CleanAsync(string id, VersionEntry[] versions)
    {
        // The index has already committed. Never report a committed delete as unsuccessful because cleanup failed.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await Parallel.ForEachAsync(versions, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = limit.Token },
                async (entry, ct) => { await store.TryDeleteAsync(BundleKey(id, entry), null, ct); });
        }
        catch (Exception ex) when (ex is ProviderRequestException or HttpRequestException or OperationCanceledException)
        { logger.LogWarning("Azure skill bundle cleanup was incomplete for {SkillId}.", id); }
    }

    private static VersionEntry Resolve(Index index, string? version) => version switch
    {
        null or "default" => index.Versions.Single(v => v.Number == index.DefaultVersion),
        "latest" => index.Versions.MaxBy(v => v.Number)!,
        _ => ResolveExact(index, version)
    };

    private static VersionEntry ResolveExact(Index index, string version)
        => index.Versions.SingleOrDefault(v => Number(v.Number) == version)
            ?? throw new ProviderRequestException("Azure skill version was not found.", 404);

    private static ProviderSkill Skill(string id, Index index)
    {
        var current = Resolve(index, null);
        return new(id, current.Name, current.Description, index.CreatedAt, Number(current.Number), Number(index.Versions.Max(v => v.Number)));
    }

    private static ProviderSkillVersion Version(string id, VersionEntry entry)
        => new(VersionId(id, entry.Number), entry.Name, entry.Description, entry.CreatedAt, id, Number(entry.Number));

    private static ProviderSkillPage<T> Page<T>(List<T> items, Func<T, string> id, Func<T, long?> createdAt, ProviderSkillQuery query)
    {
        var ordered = (query.Order == "asc" ? items.OrderBy(createdAt) : items.OrderByDescending(createdAt)).ThenBy(id, StringComparer.Ordinal).ToList();
        var skip = query.After is null ? 0 : ordered.FindIndex(x => id(x) == query.After) + 1;
        var result = ordered.Skip(skip).Take(query.Limit ?? ordered.Count).ToArray();
        return new(result, result.Length == 0 ? null : id(result[0]), result.Length == 0 ? null : id(result[^1]), skip + result.Length < ordered.Count);
    }

    private static bool ValidId(string id) => id.StartsWith("skill_", StringComparison.Ordinal) && Guid.TryParseExact(id[6..], "N", out _);
    private static string Number(int number) => number.ToString(CultureInfo.InvariantCulture);
    private static string VersionId(string id, int number) => $"{id}:{Number(number)}";
    private static string IndexKey(string id) => $"{Prefix}index/{id}.json";
    private static string BundleKey(string id, VersionEntry entry) => $"{Prefix}bundles/{id}/{entry.Bundle}.zip";
    private static ProviderRequestException Conflict() => new("The Azure skill changed concurrently. Refresh and retry.", 409);
}
