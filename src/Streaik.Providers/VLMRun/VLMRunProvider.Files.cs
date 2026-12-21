using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.VLMRun;

internal sealed partial class VLMRunProvider
{
    private const int ArtifactLimit = 10 * 1024 * 1024;
    private const int SkillPageSize = 1000;
    private static readonly Regex ArtifactIdPattern = new(@"\b(?:img|vid|aud|doc|recon|url|arr)_[a-fA-F0-9]{6}\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    private static HashSet<string> ArtifactIds(string? output)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (output is not null)
            foreach (var match in ArtifactIdPattern.EnumerateMatches(output))
            {
                ids.Add(output.Substring(match.Index, match.Length));
                if (ids.Count == FileLimit) break;
            }
        return ids;
    }

    private async IAsyncEnumerable<ResponseMcpCallItem> ArtifactsAsync(HttpClient client, string key, string scope, string run,
        [EnumeratorCancellation] CancellationToken ct, IReadOnlySet<string>? references = null, bool onlyReferenced = false)
    {
        var target = $"artifacts?{scope}={Uri.EscapeDataString(run)}";
        JsonElement list;
        try { list = onlyReferenced ? default : await NativeHttp.GetAsync<JsonElement>(client, target + $"&limit={FileLimit}", Bearer(key), ct); }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.NotFound) { list = default; }
        var entries = list.ValueKind == JsonValueKind.Array ? list : Property(list, "data");
        if (entries.ValueKind != JsonValueKind.Array) entries = Property(list, "artifacts");
        if (entries.ValueKind != JsonValueKind.Array) entries = Property(list, "items");
        var files = new Dictionary<string, (string Query, JsonElement Raw)>(StringComparer.Ordinal);
        foreach (var item in Array(entries).Take(FileLimit))
        {
            var objectId = String(item, "object_id") ?? String(item, "id");
            var filename = String(item, "filename");
            if (objectId is { Length: > 0 and <= 200 })
                files.TryAdd(objectId, ("object_id=" + Uri.EscapeDataString(objectId), item));
            else if (filename is { Length: > 0 and <= 512 })
                files.TryAdd(filename, ("filename=" + Uri.EscapeDataString(filename), item));
        }
        if (references is not null && (onlyReferenced || files.Count == 0))
            foreach (var id in references.Take(FileLimit)) files.TryAdd(id, ("object_id=" + Uri.EscapeDataString(id), default));
        var remaining = ArtifactLimit;
        foreach (var (id, (query, artifact)) in files.Take(FileLimit))
        {
            var name = (String(artifact, "filename") ?? id).Split('/', '\\')[^1];
            var fallback = String(artifact, "mime_type") ?? String(artifact, "media_type")
                ?? (ContentTypes.TryGetContentType(name, out var type) ? type : "application/octet-stream");
            var result = await DownloadArtifactAsync(client, $"{target}&{query}", fallback, key, remaining, ct);
            remaining -= result.Bytes.Length;
            var safeArtifact = Safe(artifact, key);
            var details = JsonSerializer.SerializeToElement(new { object_id = id, filename = name, media_type = result.Mime, bytes = result.Bytes.Length, raw = safeArtifact }, Json);
            yield return AgentWireMetadata.Activity(Id, $"vlmrun-file-{Guid.NewGuid():N}", "download_file",
                AgentWireMetadata.InlineFile(Id, Convert.ToBase64String(result.Bytes), result.Mime, details), new { object_id = id });
        }
    }

    private async Task<(byte[] Bytes, string Mime)> DownloadArtifactAsync(HttpClient client, string path, string fallback, string key, int limit, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        Bearer(key)(request.Headers);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { IsAbsoluteUri: true } url)
            return await DownloadPublicFileAsync(url.AbsoluteUri, fallback, limit, ct);
        await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
        return await ReadFileAsync(response, fallback, limit, ct);
    }

    private async Task<(byte[] Bytes, string Mime)> DownloadPublicFileAsync(string url, string fallback, int limit, CancellationToken ct)
    {
        using var assets = CreateClient(Assets);
        using var request = new HttpRequestMessage(HttpMethod.Get, PublicMediaDelivery.RequirePublicHttpsUri(url));
        using var response = await NativeHttp.SendAsync(assets, request, ct);
        return await ReadFileAsync(response, fallback, limit, ct);
    }

    private static async Task<(byte[] Bytes, string Mime)> ReadFileAsync(HttpResponseMessage response, string fallback, int limit, CancellationToken ct)
    {
        if (limit <= 0 || response.Content.Headers.ContentLength > limit) throw new ProviderRequestException("VLMRun file exceeds the inline size limit.", 413);
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream") mime = fallback;
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mime, out var parsed) || parsed.MediaType is not { } valid || valid.Contains('*'))
            valid = "application/octet-stream";
        await response.Content.LoadIntoBufferAsync(limit, ct);
        var data = await response.Content.ReadAsByteArrayAsync(ct);
        return (data, valid.ToLowerInvariant());
    }

    public async IAsyncEnumerable<ProviderSkill> ListSkillsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var auth = SkillsAuth();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var offset = 0; offset < 50 * SkillPageSize; offset += SkillPageSize)
        {
            var page = await NativeHttp.GetAsync<JsonElement>(client, $"skills?limit={SkillPageSize}&offset={offset}&grouped=true", auth, ct);
            if (page.ValueKind != JsonValueKind.Array) throw new JsonException("VLMRun returned an invalid skill list.");
            foreach (var raw in page.EnumerateArray())
                if (String(raw, "id") is { Length: > 0 } id && seen.Add(id)) yield return MapSkill(raw, id);
            if (page.GetArrayLength() < SkillPageSize) yield break;
        }
        throw new IOException("VLMRun skill pagination limit exceeded.");
    }

    public async IAsyncEnumerable<ProviderSkillVersion> ListSkillVersionsAsync(string skillId, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var raw = await NativeHttp.GetAsync<JsonElement>(client, $"skills/{Segment(skillId)}", SkillsAuth(), ct);
        var skill = MapSkill(raw, skillId);
        var version = skill.LatestVersion!;
        yield return new($"{skill.Id}/{version}", skill.Name, skill.Description, skill.CreatedAt, skill.Id, version);
    }

    public async Task<byte[]> DownloadSkillAsync(string skillId, string? version, CancellationToken ct)
    {
        using var client = CreateClient();
        var path = $"skills/{Segment(skillId)}";
        var auth = SkillsAuth();
        if (version is not null && version != "latest")
        {
            var skill = MapSkill(await NativeHttp.GetAsync<JsonElement>(client, path, auth, ct), skillId);
            if (!string.Equals(skill.LatestVersion, version, StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("VLMRun only serves the current skill version.", 404);
        }
        var download = await NativeHttp.GetAsync<JsonElement>(client, path + "/download", auth, ct);
        var url = String(download, "download_url") ?? throw new JsonException("VLMRun skill download has no URL.");
        var (bytes, _) = await DownloadPublicFileAsync(url, "application/zip", SkillArchiveLimits.MaxBytes, ct);
        return await NormalizeSkillAsync(bytes, ct);
    }

    private Action<System.Net.Http.Headers.HttpRequestHeaders> SkillsAuth() => ConfiguredApiKey() is { } key && !string.IsNullOrWhiteSpace(key) ? Bearer(key) : _ => { };

    private static ProviderSkill MapSkill(JsonElement raw, string id)
    {
        var version = Property(raw, "skill_version");
        var number = version.ValueKind == JsonValueKind.Number ? version.GetRawText() : String(raw, "skill_version") ?? "1";
        return new(String(raw, "id") ?? id, String(raw, "name") ?? id, String(raw, "description") ?? "", Created(String(raw, "created_at")), number, number);
    }

    private static async Task<byte[]> NormalizeSkillAsync(byte[] bytes, CancellationToken ct)
    {
        using var source = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        if (source.Entries.Count > SkillArchiveLimits.MaxFiles * 2) throw new InvalidDataException("Too many VLMRun skill archive entries.");
        var entries = source.Entries.Where(entry => entry.Name.Length != 0).ToArray();
        if (entries.Length > SkillArchiveLimits.MaxFiles || entries.Sum(entry => entry.Length) > SkillArchiveLimits.MaxBytes)
            throw new InvalidDataException("VLMRun skill archive exceeds the expanded size limit.");
        var paths = entries.Select(entry => entry.FullName.Replace('\\', '/')).ToArray();
        if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length || paths.Any(path => path.Split('/').Any(s =>
            s.Length == 0 || s is "." or ".." || s.Contains(':') || s.Any(char.IsControl)))) throw new InvalidDataException("Unsafe VLMRun skill archive path.");
        var manifest = paths.Select((path, i) => (path, i)).Where(entry => entry.path.Split('/')[^1] == "SKILL.md").ToArray();
        if (manifest is not [var file] || file.path.Count(c => c == '/') > 1 || entries[file.i].Length > 256 * 1024)
            throw new InvalidDataException("VLMRun skill archive requires one root-level manifest.");
        var rootLength = file.path.Length - "SKILL.md".Length;
        if (rootLength > 0 && paths.Any(path => !path.StartsWith(file.path[..rootLength], StringComparison.Ordinal)))
            throw new InvalidDataException("VLMRun skill files must share the manifest's root.");
        using var reader = new StreamReader(entries[file.i].Open());
        var markdown = await reader.ReadToEndAsync(ct);
        var match = Regex.Match(markdown, @"\A---\r?\n(?<body>[\s\S]*?)\r?\n---(?:\r?\n|\z)", RegexOptions.CultureInvariant);
        var name = Regex.Match(match.Groups["body"].Value, "^name:[ \\t]*['\"]?(?<name>[a-z0-9]+(?:-[a-z0-9]+)*)['\"]?[ \\t]*\\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant).Groups["name"].Value;
        if (name.Length is 0 or > 64) throw new InvalidDataException("VLMRun skill manifest has an invalid name.");
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var remaining = SkillArchiveLimits.MaxBytes;
            var buffer = new byte[16384];
            for (var i = 0; i < entries.Length; i++)
            {
                await using var target = archive.CreateEntry($"{name}/{paths[i][rootLength..]}").Open();
                await using var input = entries[i].Open();
                while (await input.ReadAsync(buffer, ct) is > 0 and var read)
                {
                    if ((remaining -= read) < 0) throw new InvalidDataException("VLMRun skill archive exceeds the expanded size limit.");
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
        }
        if (output.Length > SkillArchiveLimits.MaxBytes) throw new InvalidDataException("VLMRun skill archive exceeds the output size limit.");
        return output.ToArray();
    }
}
