using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.TerminalSkills;

public static class TerminalSkillsRegistration
{
    public static IServiceCollection AddTerminalSkills(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TerminalSkillsProvider.Id, "https://terminalskills.io/api/v1/");
        services.AddMemoryCache();
        return services.AddProvider<TerminalSkillsProvider>(TerminalSkillsProvider.Id);
    }
}

internal sealed class TerminalSkillsProvider(IHttpClientFactory clients, IMemoryCache cache, IProviderCredentials credentials) : ISkillReadProvider
{
    internal const string Id = "terminalskills";
    private const int PageLimit = 100;

    public async IAsyncEnumerable<ProviderSkill> ListSkillsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var catalog = await cache.GetOrCreateAsync((Id, "catalog"), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);
            using var client = clients.CreateClient(Id);
            var skills = new Dictionary<string, ProviderSkill>(StringComparer.OrdinalIgnoreCase);
            for (var page = 1; page <= PageLimit; page++)
            {
                var response = await ReadAsync(client, $"skills?page={page}&limit=100", ct);
                var rows = Property(response, "data");
                if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Terminal Skills returned an invalid list.");
                foreach (var row in rows.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    if (String(row, "slug") is not { } slug || !ValidSegment(slug)) continue;
                    var version = Version(row);
                    skills.TryAdd(slug, new(slug, String(row, "name") ?? slug, String(row, "description") ?? "", null, version, version));
                }
                if (Property(Property(response, "pagination"), "hasMore").ValueKind != JsonValueKind.True) return skills.Values.ToArray();
                if (rows.GetArrayLength() == 0) throw new JsonException("Terminal Skills returned an empty page before the end of the catalog.");
            }
            throw new JsonException("Terminal Skills pagination exceeded the page limit.");
        });
        foreach (var skill in catalog!)
        {
            ct.ThrowIfCancellationRequested();
            yield return skill;
        }
    }

    public async IAsyncEnumerable<ProviderSkillVersion> ListSkillVersionsAsync(string skillId, [EnumeratorCancellation] CancellationToken ct)
    {
        var detail = await DetailAsync(skillId, ct);
        var version = Version(detail);
        yield return new($"{Id}/{skillId}:{version}", String(detail, "name") ?? skillId, String(detail, "description") ?? "", null, skillId, version);
    }

    public async Task<byte[]> DownloadSkillAsync(string skillId, string? version, CancellationToken ct)
    {
        if (version is not null && !ValidSegment(version)) throw new ProviderRequestException("Invalid Terminal Skills version.");
        var detail = await DetailAsync(skillId, ct);
        if (version is not null && !version.Equals(Version(detail), StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Terminal Skills version not found.", 404);

        var slug = String(detail, "slug") ?? skillId;
        var name = SpecName(slug);
        var markdown = Body(String(detail, "bodyMarkdown") ?? "");
        if (string.IsNullOrWhiteSpace(markdown)) markdown = $"# {name}\n";
        var manifest = new StringBuilder("---\n");
        Field("name", name);
        Field("description", Scalar(String(detail, "description"), 1024) ?? "Terminal Skills agent skill.");
        Field("license", Scalar(String(detail, "license"), 200));
        Field("compatibility", Scalar(String(detail, "compatibility"), 500));
        manifest.Append("metadata:\n");
        Field("terminalskills-slug", slug, "  ");
        Field("terminalskills-version", Version(detail), "  ");
        foreach (var field in new[] { "author", "category", "downloads", "stars" })
        {
            var value = Property(detail, field);
            Field("terminalskills-" + field, value.ValueKind == JsonValueKind.Number ? value.GetRawText() : String(detail, field), "  ");
        }
        foreach (var (field, label) in new[] { ("tags", "tags"), ("supportedAgents", "supported-agents"), ("useCases", "use-cases") })
            Field("terminalskills-" + label, string.Join(", ", Array(Property(detail, field)).Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase)), "  ");
        // Agent Skills metadata values are strings. Keep the provider's JSON as a scalar, not a YAML subtree.
        var extras = detail.EnumerateObject().Where(field => field.Name != "bodyMarkdown").ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
        var credential = credentials.GetApiKey(Id);
        var safe = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(extras, Json), string.IsNullOrEmpty(credential) ? "\0" : credential);
        Field("terminalskills-raw", safe.GetRawText(), "  ");
        manifest.Append("---\n\n").Append(markdown);
        if (manifest[^1] != '\n') manifest.Append('\n');

        var text = manifest.ToString();
        if (Encoding.UTF8.GetByteCount(text) > SkillArchiveLimits.MaxBytes) throw new ProviderRequestException("Terminal Skills archive is too large.", 413);
        ct.ThrowIfCancellationRequested();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var target = zip.CreateEntry($"{name}/SKILL.md", CompressionLevel.Optimal).Open();
            await target.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
        }
        if (buffer.Length > SkillArchiveLimits.MaxBytes) throw new ProviderRequestException("Terminal Skills archive is too large.", 413);
        return buffer.ToArray();

        void Field(string field, string? value, string indent = "")
        {
            if (!string.IsNullOrWhiteSpace(value)) manifest.Append(indent).Append(field).Append(": ").Append(JsonSerializer.Serialize(value, Json)).Append('\n');
        }
    }

    private async Task<JsonElement> DetailAsync(string id, CancellationToken ct)
    {
        if (!ValidSegment(id)) throw new ProviderRequestException("Invalid Terminal Skills ID.");
        using var client = clients.CreateClient(Id);
        var raw = await ReadAsync(client, $"skills/{Uri.EscapeDataString(id)}", ct);
        var detail = Property(raw, "data");
        if (detail.ValueKind != JsonValueKind.Object || String(detail, "slug") is { } slug && !slug.Equals(id, StringComparison.OrdinalIgnoreCase))
            throw new JsonException("Terminal Skills returned an invalid skill detail.");
        return detail;
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new ProviderRequestException("Terminal Skills resource not found.", 404);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(SkillArchiveLimits.MaxBytes, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (raw.ValueKind != JsonValueKind.Object || Property(raw, "success").ValueKind == JsonValueKind.False)
            throw new JsonException("Terminal Skills returned an invalid response.");
        return raw;
    }

    private static bool ValidSegment(string value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..")
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+');

    private static string Version(JsonElement detail)
        => String(detail, "version")?.Trim() is { } version && ValidSegment(version) ? version : "1.0.0";

    private static string? Scalar(string? value, int limit)
        => value is null ? null : new string(value.Take(limit).Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();

    private static string SpecName(string slug)
    {
        var words = new string(slug.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray())
            .Split('-', StringSplitOptions.RemoveEmptyEntries);
        var value = string.Join('-', words);
        return value.Length == 0 ? "skill" : value[..Math.Min(value.Length, 64)].TrimEnd('-');
    }

    private static string Body(string markdown)
    {
        var normalized = markdown.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalized.StartsWith("---\n", StringComparison.Ordinal) && normalized.IndexOf("\n---\n", 3, StringComparison.Ordinal) is >= 0 and var end)
            return normalized[(end + 5)..];
        return normalized;
    }
}
