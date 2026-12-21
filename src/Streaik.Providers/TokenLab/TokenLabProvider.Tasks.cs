using System.Buffers.Text;
using System.Net.Http.Json;
using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class TokenLabProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private const string TaskPrefix = "/v1/tasks/";
    private static readonly Uri ApiOrigin = new("https://api.tokenlab.sh/");

    private sealed record TaskResult(JsonElement Body, Dictionary<string, string> Headers)
    {
        internal string? Status => Field(Body, "status", "state")?.ToLowerInvariant();
        internal bool Failed => Status is "failed" or "failure" or "error" or "cancelled" or "canceled";
        internal bool Completed => Status is "completed" or "complete" or "succeeded" or "success" or "done";
    }

    private static HttpContent JsonBody(Dictionary<string, JsonElement> fields) => JsonContent.Create(fields, options: Json);

    private async Task<TaskResult> SendTaskAsync(HttpMethod method, string path, HttpContent? content, string key,
        IReadOnlyDictionary<string, string> headers, int inlineLimit, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, method, path, content, "Bearer", key, headers, ct);
        await response.Content.LoadIntoBufferAsync((inlineLimit + 2L) / 3 * 4 + 1024 * 1024, ct);
        return new(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private static string? Field(JsonElement body, params string[] names)
    {
        foreach (var name in names)
            if (Property(body, name) is { ValueKind: JsonValueKind.String or JsonValueKind.Number } value && value.ToString() is { Length: > 0 } text)
                return text;
        foreach (var name in new[] { "data", "task", "result", "output" })
            if (Property(body, name) is { ValueKind: JsonValueKind.Object } child && Field(child, names) is { } nested)
                return nested;
        return null;
    }

    private static string? ReadTaskId(JsonElement body)
    {
        var id = Field(body, "task_id", "taskId", "id");
        if (Field(body, "poll_url", "pollUrl") is { } poll)
        {
            // Only the canonical task resource may be fetched with a TokenLab credential.
            if (!Uri.TryCreate(ApiOrigin, poll, out var uri) || uri.Scheme != ApiOrigin.Scheme || uri.IdnHost != ApiOrigin.IdnHost
                || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
                || !uri.AbsolutePath.StartsWith(TaskPrefix, StringComparison.Ordinal))
                throw new JsonException("TokenLab returned an invalid task poll URL.");
            var pathId = Uri.UnescapeDataString(uri.AbsolutePath[TaskPrefix.Length..]);
            if (!NativeVideoMedia.ValidId(pathId) || id is not null && id != pathId)
                throw new JsonException("TokenLab returned an invalid task poll URL.");
            id = pathId;
        }
        if (id is not null && !NativeVideoMedia.ValidId(id)) throw new JsonException("TokenLab returned an invalid task ID.");
        return id;
    }

    private static IEnumerable<(string Value, string? RevisedPrompt)> Outputs(JsonElement node, string kind)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
                foreach (var asset in Outputs(item, kind)) yield return asset;
        }
        else if (node.ValueKind == JsonValueKind.Object)
        {
            var revised = String(node, "revised_prompt");
            var asset = String(node, "b64_json") ?? String(node, "base64") ?? String(node, $"{kind}_url")
                ?? String(node, $"{kind}Url") ?? String(node, kind) ?? String(node, "url");
            if (!string.IsNullOrWhiteSpace(asset)) yield return (asset, revised);
            foreach (var name in new[] { "data", "result", "results", "output", "outputs", kind, kind + "s" })
                foreach (var child in Outputs(Property(node, name), kind)) yield return child;
        }
    }

    private static async Task<(string Data, string Mime, int Bytes)> InlineAsync(HttpClient delivery, string value,
        string fallback, string key, int remaining, CancellationToken ct)
    {
        var mime = fallback;
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var end = value.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
            if (end is < 6 or > 80) throw new JsonException("Invalid TokenLab data URL.");
            mime = value[5..end];
            value = value[(end + 8)..];
        }
        else if (Uri.TryCreate(value, UriKind.Absolute, out _))
        {
            if (value.Contains(key, StringComparison.Ordinal)) throw new JsonException("TokenLab returned an unsafe media URL.");
            (value, mime) = await PublicMediaDelivery.DownloadAsync(delivery, value, fallback, remaining, ct);
        }
        if (!mime.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase)
            || !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mime, out _)
            || !Base64.IsValid(value.AsSpan(), out var bytes) || bytes == 0)
            throw new JsonException("TokenLab returned invalid inline media.");
        if (bytes > remaining) throw new ProviderRequestException("TokenLab output exceeds the inline size limit.", 413);
        return (value, mime, bytes);
    }

    private static JsonElement SafeTask(TaskResult task, string key, string kind)
        => NativeMediaOptions.SafeMediaResult(task.Body, key, Outputs(task.Body, kind).Select(asset => asset.Value));

    private static string TaskError(TaskResult task, string key)
        => ProviderErrorText.Sanitize(String(Property(task.Body, "error"), "message") ?? Field(task.Body, "error", "message", "detail"), [key])
            ?? "TokenLab media generation failed.";
}
