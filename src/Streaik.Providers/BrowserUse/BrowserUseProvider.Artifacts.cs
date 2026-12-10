using System.Runtime.CompilerServices;
using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class BrowserUseProvider
{
    private sealed record Artifact(string Name, string Url, string MediaType, string Path, string Kind, long? Size, DateTimeOffset? LastModified, int ExpiresInSeconds);

    private static async Task<List<Artifact>> ReadArtifactsAsync(HttpClient client, string key, Guid? workspace, Guid? browser,
        DateTimeOffset? since, CancellationToken ct)
    {
        var files = new List<Artifact>();
        if (workspace is { } workspaceId)
            await foreach (var file in ReadAsync($"workspaces/{workspaceId:D}/files", "workspace", 60)) files.Add(file);
        if (browser is { } browserId)
            await foreach (var file in ReadAsync($"browsers/{browserId:D}/downloads", "download", 900)) files.Add(file);
        return files;

        async IAsyncEnumerable<Artifact> ReadAsync(string path, string kind, int expiresIn, [EnumeratorCancellation] CancellationToken artifactCt = default)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, artifactCt);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            var seenPaths = new HashSet<string>(StringComparer.Ordinal);
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            for (var i = 0; i < 10; i++)
            {
                var query = cursor is null ? "?includeUrls=true&limit=100" : $"?includeUrls=true&limit=100&cursor={Uri.EscapeDataString(cursor)}";
                JsonElement page;
                try { page = await SendAsync(client, key, HttpMethod.Get, path + query, budget.Token); }
                catch (Exception ex) when (!ct.IsCancellationRequested && !artifactCt.IsCancellationRequested
                    && (ex is HttpRequestException or JsonException or OperationCanceledException)) { yield break; }
                foreach (var file in Array(Property(page, "files")))
                {
                    if (String(file, "path") is not { Length: > 0 } filePath || filePath.StartsWith("uploads/", StringComparison.Ordinal)) continue;
                    var changed = Timestamp(file, "lastModified");
                    // These are session/workspace listings, not run-specific endpoints.
                    if (changed is null || since is null || changed.Value < since.Value.AddSeconds(-1)) continue;
                    var name = filePath.Split('/', '\\')[^1];
                    if (name is "" or "." or ".." || name.Any(char.IsControl) || !TryHttps(String(file, "url"), out var url) || !seenPaths.Add(filePath)) continue;
                    yield return new Artifact(name, url!.AbsoluteUri, ArtifactMediaType(name), filePath, kind, Number(Property(file, "size")), changed, expiresIn);
                }
                cursor = String(page, "nextCursor");
                if (Property(page, "hasMore").ValueKind != JsonValueKind.True || string.IsNullOrEmpty(cursor) || !seenCursors.Add(cursor)) yield break;
            }
        }
    }

    private static string ArtifactMediaType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif",
        ".pdf" => "application/pdf", ".txt" => "text/plain", ".csv" => "text/csv", ".json" => "application/json",
        ".zip" => "application/zip", ".mp4" => "video/mp4", _ => "application/octet-stream"
    };
}
