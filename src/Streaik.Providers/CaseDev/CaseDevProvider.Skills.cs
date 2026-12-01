using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CaseDevProvider
{
    public async IAsyncEnumerable<ProviderSkill> ListSkillsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? cursor = null;
        do
        {
            var path = "skills/custom?limit=100" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            var page = await NativeHttp.GetAsync<JsonElement>(client, path, Bearer(key), ct);
            foreach (var skill in Array(Property(page, "skills")))
            {
                if (String(skill, "slug") is not { } slug || !ValidSlug(slug) || !seen.Add(slug)) continue;
                var version = Version(skill);
                yield return new(slug, String(skill, "name") ?? slug, String(skill, "summary") ?? "", CreatedAt(skill), version, version);
            }
            cursor = Property(page, "has_more").ValueKind == JsonValueKind.True ? String(page, "next_cursor") : null;
        }
        while (!string.IsNullOrWhiteSpace(cursor) && visited.Add(cursor));
    }

    public async IAsyncEnumerable<ProviderSkillVersion> ListSkillVersionsAsync(string skillId, [EnumeratorCancellation] CancellationToken ct)
    {
        var detail = await ReadSkillAsync(skillId, ct);
        var version = Version(detail);
        yield return new($"{Id}/{skillId}:{version}", String(detail, "name") ?? skillId, String(detail, "summary") ?? "",
            CreatedAt(detail), skillId, version);
    }

    public async Task<byte[]> DownloadSkillAsync(string skillId, string? version, CancellationToken ct)
    {
        var detail = await ReadSkillAsync(skillId, ct);
        if (version is not null && !version.Equals(Version(detail), StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Case.dev skill version not found.", 404);
        var slug = String(detail, "slug") is { } actual && ValidSlug(actual) ? actual : skillId;
        var specName = new string(slug.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').Take(64).ToArray()).Trim('-');
        if (specName.Length == 0) specName = "skill";
        var content = String(detail, "content") ?? "";
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal) || normalized.IndexOf("\n---\n", StringComparison.Ordinal) <= 4)
        {
            var summary = String(detail, "summary")?.Trim();
            if (string.IsNullOrEmpty(summary)) summary = "Imported from Case.dev custom skill";
            var description = JsonSerializer.Serialize(summary); // JSON-quoted scalars are also valid YAML.
            content = $"---\nname: {specName}\ndescription: {description}\n---\n\n" +
                (string.IsNullOrWhiteSpace(content) ? $"# {String(detail, "name") ?? slug}\n" : content.TrimStart());
        }
        if (Encoding.UTF8.GetByteCount(content) > SkillArchiveLimits.MaxBytes)
            throw new ProviderRequestException("Case.dev skill exceeds the archive limit.", 413);
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry($"{specName}/SKILL.md", CompressionLevel.Optimal);
            await using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            await writer.WriteAsync(content.AsMemory(), ct);
        }
        if (buffer.Length > SkillArchiveLimits.MaxBytes) throw new ProviderRequestException("Case.dev skill exceeds the archive limit.", 413);
        return buffer.ToArray();
    }

    private async Task<JsonElement> ReadSkillAsync(string skillId, CancellationToken ct)
    {
        if (!ValidSlug(skillId)) throw new ProviderRequestException("Invalid Case.dev skill ID.");
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"skills/{Uri.EscapeDataString(skillId)}");
        Bearer(ApiKey())(request.Headers);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new ProviderRequestException("Case.dev skill not found.", 404);
        if (!response.IsSuccessStatusCode) throw new IOException($"Case.dev skill request failed ({(int)response.StatusCode}).");
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static bool ValidSlug(string slug) => slug.Length is > 0 and <= 200 && slug is not ("." or "..")
        && slug.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static string Version(JsonElement skill) => Property(skill, "version") switch
    {
        { ValueKind: JsonValueKind.Number } number => number.GetRawText(),
        { ValueKind: JsonValueKind.String } text when !string.IsNullOrWhiteSpace(text.GetString()) => text.GetString()!.Trim(),
        _ => "1",
    };

    private static long? CreatedAt(JsonElement skill) => DateTimeOffset.TryParse(String(skill, "created_at"), CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var created) ? created.ToUnixTimeSeconds() : null;
}
