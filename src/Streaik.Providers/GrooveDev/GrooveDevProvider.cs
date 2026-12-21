using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.GrooveDev;

public static class GrooveDevRegistration
{
    public static IServiceCollection AddGrooveDev(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GrooveDevProvider.Id, "https://docs.groovedev.ai/api/v1/");
        services.AddMemoryCache();
        return services.AddProvider<GrooveDevProvider>(GrooveDevProvider.Id);
    }
}

internal sealed class GrooveDevProvider(IHttpClientFactory clients, IMemoryCache cache) : ISkillReadProvider
{
    internal const string Id = "groovedev";
    private const string Latest = "latest";

    public async IAsyncEnumerable<ProviderSkill> ListSkillsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var (id, row) in await CatalogAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            yield return new(id, Name(row, id), String(row, "description") ?? "", Timestamp(row, "created_at"), Latest, Latest);
        }
    }

    public async IAsyncEnumerable<ProviderSkillVersion> ListSkillVersionsAsync(string skillId, [EnumeratorCancellation] CancellationToken ct)
    {
        var row = await FindAsync(skillId, ct);
        RequireListed(row);
        var id = String(row, "id") ?? skillId;
        yield return new($"{Id}/{id}:{Latest}", Name(row, id), String(row, "description") ?? "",
            Timestamp(row, "updated_at") ?? Timestamp(row, "created_at"), id, Latest);
    }

    public async Task<byte[]> DownloadSkillAsync(string skillId, string? version, CancellationToken ct)
    {
        var row = await FindAsync(skillId, ct);
        if (version is not null)
        {
            RequireListed(row);
            if (!version.Equals(Latest, StringComparison.OrdinalIgnoreCase)
                && !version.Equals(String(row, "version")?.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("GrooveDev skill version not found.", 404);
        }

        var id = String(row, "id") ?? skillId;
        var raw = await ReadAsync($"skills/{Uri.EscapeDataString(id)}/content", ct);
        if (Property(raw, "content").ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new JsonException("GrooveDev returned invalid skill content.");

        var name = string.Join('-', new string(id.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray())
            .Split('-', StringSplitOptions.RemoveEmptyEntries));
        name = name.Length == 0 ? "skill" : name[..Math.Min(name.Length, 64)].TrimEnd('-');
        var description = String(row, "description")?.Trim();
        if (string.IsNullOrEmpty(description)) description = "Imported from GrooveDev skill";
        if (description.Length > 1024) description = description[..1024];

        var source = (String(raw, "content") ?? "").TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);
        var end = source.StartsWith("---\n", StringComparison.Ordinal) ? source.IndexOf("\n---\n", 3, StringComparison.Ordinal) : -1;
        var body = (end >= 0 ? source[(end + 5)..] : source).TrimStart('\n');
        if (string.IsNullOrWhiteSpace(body)) body = $"# {Name(row, id)}\n";

        // The list DTO is fixed; the existing Agent Skills manifest supports string metadata.
        var extras = raw.EnumerateObject().Where(field => field.Name != "content").ToDictionary(field => field.Name, field => field.Value);
        var native = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(new
        {
            catalog = row.ValueKind == JsonValueKind.Object ? (JsonElement?)row : null,
            content = extras,
            frontmatter = end >= 0 ? source[4..Math.Max(4, end)] : null
        }, Json), "\0");
        var manifest = $"---\nname: {Quote(name)}\ndescription: {Quote(description)}\nmetadata:\n  groovedev-raw: {Quote(native.GetRawText())}\n---\n\n{body}";
        if (Encoding.UTF8.GetByteCount(manifest) > SkillArchiveLimits.MaxBytes)
            throw new ProviderRequestException("GrooveDev skill archive is too large.", 413);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var target = zip.CreateEntry($"{name}/SKILL.md", CompressionLevel.Optimal).Open();
            await target.WriteAsync(Encoding.UTF8.GetBytes(manifest), ct);
        }
        if (buffer.Length > SkillArchiveLimits.MaxBytes)
            throw new ProviderRequestException("GrooveDev skill archive is too large.", 413);
        return buffer.ToArray();
    }

    private async Task<Dictionary<string, JsonElement>> CatalogAsync(CancellationToken ct)
        => (await cache.GetOrCreateAsync((Id, "catalog"), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(2);
            var raw = await ReadAsync("skills", ct);
            if (Property(raw, "skills") is not { ValueKind: JsonValueKind.Array } skills)
                throw new JsonException("GrooveDev returned an invalid skill list.");
            var catalog = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in skills.EnumerateArray())
                if (String(row, "id") is { } id && ValidId(id)) catalog.TryAdd(id, row);
            return catalog;
        }))!;

    private async Task<JsonElement> FindAsync(string id, CancellationToken ct)
    {
        if (!ValidId(id)) throw new ProviderRequestException("Invalid GrooveDev skill ID.");
        return (await CatalogAsync(ct)).GetValueOrDefault(id);
    }

    private async Task<JsonElement> ReadAsync(string path, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new ProviderRequestException("GrooveDev skill not found.", 404);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(SkillArchiveLimits.MaxBytes, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static void RequireListed(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("GrooveDev skill not found.", 404);
    }

    private static bool ValidId(string id) => id is { Length: > 0 and <= 256 } && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+');
    private static string Quote(string value) => JsonSerializer.Serialize(value, Json);
    private static string Name(JsonElement row, string id) => String(row, "name") is { } name && !string.IsNullOrWhiteSpace(name) ? name : id;
    private static long? Timestamp(JsonElement row, string field)
        => DateTimeOffset.TryParse(String(row, field), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUnixTimeSeconds() : null;
}
