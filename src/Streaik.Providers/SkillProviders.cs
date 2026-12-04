using System.Text.Json.Serialization;

namespace Streaik.Providers;

public sealed record ProviderSkill(string Id, string Name, string Description,
    [property: JsonPropertyName("created_at")] long? CreatedAt,
    [property: JsonPropertyName("default_version")] string? DefaultVersion,
    [property: JsonPropertyName("latest_version")] string? LatestVersion)
{
    public string Object => "skill";
}

public sealed record ProviderSkillVersion(string Id, string Name, string Description,
    [property: JsonPropertyName("created_at")] long? CreatedAt,
    [property: JsonPropertyName("skill_id")] string SkillId, string Version)
{
    public string Object => "skill.version";
}

public interface ISkillReadProvider
{
    IAsyncEnumerable<ProviderSkill> ListSkillsAsync(CancellationToken ct);
    IAsyncEnumerable<ProviderSkillVersion> ListSkillVersionsAsync(string skillId, CancellationToken ct);
    Task<byte[]> DownloadSkillAsync(string skillId, string? version, CancellationToken ct);
}

public interface ISkillUploadProvider
{
    Task<ProviderSkill> UploadSkillAsync(byte[] archive, CancellationToken ct);
}

// Host-owned storage. A gateway must authenticate the caller using its host policy, not provider key headers.
public interface IHostAuthenticatedSkillProvider { }

public sealed record DeletedSkill(string Id, bool Deleted)
{
    public string Object => "skill.deleted";
}

public sealed record DeletedSkillVersion(string Id, bool Deleted, string Version)
{
    public string Object => "skill.version.deleted";
}

public sealed record ProviderSkillPage<T>(T[] Data,
    [property: JsonPropertyName("first_id")] string? FirstId,
    [property: JsonPropertyName("last_id")] string? LastId,
    [property: JsonPropertyName("has_more")] bool HasMore)
{
    public string Object => "list";
}

public readonly record struct ProviderSkillQuery(string? After, int? Limit, string? Order);
public readonly record struct ProviderSkillScope(string? Project, string? Organization);

public interface ISkillLifecycleProvider
{
    Task<ProviderSkillPage<ProviderSkill>> ListSkillPageAsync(ProviderSkillQuery query, ProviderSkillScope scope, CancellationToken ct);
    Task<ProviderSkillPage<ProviderSkillVersion>> ListSkillVersionPageAsync(string skillId, ProviderSkillQuery query, ProviderSkillScope scope, CancellationToken ct);
    Task<ProviderSkill> GetSkillAsync(string skillId, ProviderSkillScope scope, CancellationToken ct);
    Task<ProviderSkill> UpdateSkillDefaultVersionAsync(string skillId, string version, ProviderSkillScope scope, CancellationToken ct);
    Task<DeletedSkill> DeleteSkillAsync(string skillId, ProviderSkillScope scope, CancellationToken ct);
    Task<ProviderSkillVersion> GetSkillVersionAsync(string skillId, string version, ProviderSkillScope scope, CancellationToken ct);
    Task<DeletedSkillVersion> DeleteSkillVersionAsync(string skillId, string version, ProviderSkillScope scope, CancellationToken ct);
    Task<byte[]> DownloadSkillAsync(string skillId, string? version, ProviderSkillScope scope, CancellationToken ct);
}

public interface ISkillManagementProvider : ISkillLifecycleProvider
{
    Task<ProviderSkill> CreateSkillAsync(HttpContent content, ProviderSkillScope scope, CancellationToken ct);
    Task<ProviderSkillVersion> CreateSkillVersionAsync(string skillId, HttpContent content, ProviderSkillScope scope, CancellationToken ct);
}

public sealed record ProviderSkillArchive(byte[] Content, string Name, string Description);

// For stores that consume validated skill bundles, rather than forwarding an upstream wire request.
public interface ISkillArchiveManagementProvider : ISkillLifecycleProvider
{
    Task<ProviderSkill> CreateSkillAsync(ProviderSkillArchive archive, CancellationToken ct);
    Task<ProviderSkillVersion> CreateSkillVersionAsync(string skillId, ProviderSkillArchive archive, bool setDefault, CancellationToken ct);
}

public static class SkillArchiveLimits
{
    public const int MaxBytes = 16 * 1024 * 1024;
    public const int MaxFiles = 512;
}
