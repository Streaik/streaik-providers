using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Streaik.Providers.OpenAI;

public sealed partial class OpenAIProvider
{
    private const string SkillsPath = "v1/skills";

    public IAsyncEnumerable<ProviderSkill> ListSkillsAsync(CancellationToken ct)
        => ReadSkillPages<ProviderSkill>(SkillsPath, ct);

    public IAsyncEnumerable<ProviderSkillVersion> ListSkillVersionsAsync(string skillId, CancellationToken ct)
        => ReadSkillPages<ProviderSkillVersion>(SkillVersionsPath(skillId), ct);

    public Task<ProviderSkillPage<ProviderSkill>> ListSkillPageAsync(ProviderSkillQuery query, ProviderSkillScope scope, CancellationToken ct)
        => SendSkillAsync<ProviderSkillPage<ProviderSkill>>(HttpMethod.Get, SkillListPath(SkillsPath, query), scope, ct);

    public Task<ProviderSkillPage<ProviderSkillVersion>> ListSkillVersionPageAsync(string skillId, ProviderSkillQuery query, ProviderSkillScope scope, CancellationToken ct)
        => SendSkillAsync<ProviderSkillPage<ProviderSkillVersion>>(HttpMethod.Get, SkillListPath(SkillVersionsPath(skillId), query), scope, ct);

    public Task<ProviderSkill> CreateSkillAsync(HttpContent content, ProviderSkillScope scope, CancellationToken ct)
        => SendSkillAsync<ProviderSkill>(HttpMethod.Post, SkillsPath, scope, ct, content);

    public Task<ProviderSkill> GetSkillAsync(string skillId, ProviderSkillScope scope, CancellationToken ct)
        => SendSkillAsync<ProviderSkill>(HttpMethod.Get, SkillPath(skillId), scope, ct);

    public Task<ProviderSkill> UpdateSkillDefaultVersionAsync(string skillId, string version, ProviderSkillScope scope, CancellationToken ct)
        => SendSkillAsync<ProviderSkill>(HttpMethod.Post, SkillPath(skillId), scope, ct, JsonContent.Create(new { default_version = version }));

    public Task<DeletedSkill> DeleteSkillAsync(string skillId, ProviderSkillScope scope, CancellationToken ct)
        => SendSkillAsync<DeletedSkill>(HttpMethod.Delete, SkillPath(skillId), scope, ct);

    public Task<ProviderSkillVersion> CreateSkillVersionAsync(string skillId, HttpContent content, ProviderSkillScope scope, CancellationToken ct)
        => SendSkillAsync<ProviderSkillVersion>(HttpMethod.Post, SkillVersionsPath(skillId), scope, ct, content);

    public Task<ProviderSkillVersion> GetSkillVersionAsync(string skillId, string version, ProviderSkillScope scope, CancellationToken ct)
        => SendSkillAsync<ProviderSkillVersion>(HttpMethod.Get, SkillVersionPath(skillId, version), scope, ct);

    public Task<DeletedSkillVersion> DeleteSkillVersionAsync(string skillId, string version, ProviderSkillScope scope, CancellationToken ct)
        => SendSkillAsync<DeletedSkillVersion>(HttpMethod.Delete, SkillVersionPath(skillId, version), scope, ct);

    public Task<byte[]> DownloadSkillAsync(string skillId, string? version, CancellationToken ct)
        => DownloadSkillAsync(skillId, version, default, ct);

    public async Task<byte[]> DownloadSkillAsync(string skillId, string? version, ProviderSkillScope scope, CancellationToken ct)
    {
        var path = version is null ? SkillPath(skillId) : SkillVersionPath(skillId, version);
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Get, path + "/content");
        AuthenticateSkill(request.Headers, scope);
        request.Headers.Accept.ParseAdd("application/binary");
        using var response = await NativeHttp.SendAsync(client, request, ct);
        if (response.Content.Headers.ContentLength > SkillArchiveLimits.MaxBytes)
            throw new ProviderRequestException("The provider skill ZIP exceeds the size limit.", 413);
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        for (int read; (read = await source.ReadAsync(buffer, ct)) != 0;)
        {
            if (output.Length + read > SkillArchiveLimits.MaxBytes)
                throw new ProviderRequestException("The provider skill ZIP exceeds the size limit.", 413);
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    public async Task<ProviderSkill> UploadSkillAsync(byte[] archive, CancellationToken ct)
    {
        using var multipart = new MultipartFormDataContent();
        var file = new ByteArrayContent(archive);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        multipart.Add(file, "files", "skill.zip");
        return await CreateSkillAsync(multipart, default, ct);
    }

    private async Task<T> SendSkillAsync<T>(HttpMethod method, string path, ProviderSkillScope scope, CancellationToken ct, HttpContent? content = null)
    {
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(method, path) { Content = content };
        AuthenticateSkill(request.Headers, scope);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await NativeHttp.ReadAsync<T>(response, JsonSerializerOptions.Web, ct);
    }

    private void AuthenticateSkill(HttpRequestHeaders headers, ProviderSkillScope scope)
    {
        Authenticate(headers, RequireKey());
        if (scope.Project is not null) headers.TryAddWithoutValidation(ProjectHeader, scope.Project);
        if (scope.Organization is not null) headers.TryAddWithoutValidation(OrganizationHeader, scope.Organization);
    }

    private static string SkillPath(string id) => $"{SkillsPath}/{SkillSegment(id)}";
    private static string SkillVersionsPath(string id) => $"{SkillPath(id)}/versions";
    private static string SkillVersionPath(string id, string version) => $"{SkillVersionsPath(id)}/{SkillSegment(version)}";

    private static string SkillListPath(string path, ProviderSkillQuery query)
    {
        var parameters = new List<string>(3);
        if (query.After is { } after) parameters.Add("after=" + Uri.EscapeDataString(after));
        if (query.Limit is { } limit) parameters.Add("limit=" + limit.ToString(CultureInfo.InvariantCulture));
        if (query.Order is { } order) parameters.Add("order=" + Uri.EscapeDataString(order));
        return parameters.Count == 0 ? path : path + "?" + string.Join('&', parameters);
    }

    private async IAsyncEnumerable<T> ReadSkillPages<T>(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequireKey();
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? after = null;
        for (var i = 0; i < 100; i++)
        {
            var url = after is null ? path : $"{path}?after={Uri.EscapeDataString(after)}";
            var page = await NativeHttp.GetAsync<SkillPage<T>>(client, url, headers => Authenticate(headers, key), ct);
            foreach (var item in page.Data ?? []) yield return item;
            if (!page.HasMore) yield break;
            after = page.LastId;
            if (string.IsNullOrWhiteSpace(after) || !seen.Add(after)) break;
        }
        throw new ProviderRequestException("The provider returned an incomplete skill catalog.", 502);
    }

    private static string SkillSegment(string value)
        => !string.IsNullOrWhiteSpace(value) && value is not ("." or "..")
            ? Uri.EscapeDataString(value) : throw new ArgumentException("Invalid skill path segment.", nameof(value));

    private sealed record SkillPage<T>(T[]? Data,
        [property: JsonPropertyName("has_more")] bool HasMore,
        [property: JsonPropertyName("last_id")] string? LastId);
}
