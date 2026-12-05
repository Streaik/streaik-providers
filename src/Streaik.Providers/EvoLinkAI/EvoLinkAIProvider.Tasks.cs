using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EvoLinkAI;

internal sealed partial class EvoLinkAIProvider
{
    private const int ImageLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> MediaControls = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "input", "store", "stream_format" };
    private static readonly HashSet<string> PollControls = new(StringComparer.OrdinalIgnoreCase)
        { "poll_interval_seconds", "pollIntervalSeconds", "poll_timeout_minutes", "pollTimeoutMinutes", "poll_max_attempts", "pollMaxAttempts" };
    private sealed record Job(string? Id, string Status, JsonElement Body, Dictionary<string, string> Headers)
    {
        internal bool Succeeded => Status is "completed" or "success" or "succeeded";
        internal bool Failed => Status is "failed" or "error" or "cancelled" or "canceled" or "expired";
    }
    private sealed record MediaResult(string Data, string? Format = null);

    private static Dictionary<string, JsonElement> Options(Dictionary<string, JsonElement>? input, bool scoped = false)
        => scoped ? NativeMediaOptions.ReadScoped(Id, input, MediaControls) : NativeMediaOptions.Read(Id, input, MediaControls);

    private static int PollOption(Dictionary<string, JsonElement> body, string key, string alias, int fallback, int ceiling)
    {
        var value = body.FirstOrDefault(pair => pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
            || pair.Key.Equals(alias, StringComparison.OrdinalIgnoreCase)).Value;
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return fallback;
        var valid = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)
            ? n : value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out n) ? n : 0;
        return valid > 0 ? Math.Min(valid, ceiling) : throw new ProviderRequestException($"EvoLinkAI {key} must be a positive integer.");
    }

    private async Task<(Job Create, Job Final)> RunAsync(string path, Dictionary<string, JsonElement> body, string kind,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var interval = PollOption(body, "poll_interval_seconds", "pollIntervalSeconds", 2, 60);
        var minutes = PollOption(body, "poll_timeout_minutes", "pollTimeoutMinutes", 10, 10);
        var attempts = PollOption(body, "poll_max_attempts", "pollMaxAttempts", 600, 600);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(minutes));
        try
        {
            var started = await SubmitAsync(path, body, kind, headers, limit.Token);
            var current = started;
            for (var attempt = 0; !current.Succeeded && !current.Failed; attempt++)
            {
                if (!ValidId(current.Id)) throw new JsonException("EvoLinkAI returned no safe task ID.");
                if (attempt == attempts) throw new ProviderRequestException("EvoLinkAI task did not finish within the polling limit.", 504);
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(interval), limit.Token);
                current = await ReadJobAsync(current.Id!, kind, headers, limit.Token);
            }
            if (current.Failed) throw new IOException(Error(current));
            return (started, current);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            throw new ProviderRequestException("EvoLinkAI task polling timed out.", 504);
        }
    }

    private async Task<Job> SubmitAsync(string path, Dictionary<string, JsonElement> body, string kind,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        foreach (var key in body.Keys.Where(PollControls.Contains).ToArray()) body.Remove(key);
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, path, body, Bearer(ApiKey()), headers, Json, ct);
        return ReadJob(raw, kind, NativeHttp.SafeResponseMetadataHeaders(upstream).Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase));
    }

    private async Task<Job> ReadJobAsync(string id, string kind, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, "tasks/" + Uri.EscapeDataString(id), null, "Bearer", ApiKey(), headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return ReadJob(raw, kind, NativeHttp.SafeResponseMetadataHeaders(response), id);
    }

    private static Job ReadJob(JsonElement raw, string kind, Dictionary<string, string> headers, string? fallbackId = null)
    {
        var data = Property(raw, "data");
        var id = JobId(data) ?? JobId(raw) ?? fallbackId;
        if (fallbackId is not null && id != fallbackId) throw new JsonException("EvoLinkAI returned a mismatched task ID.");
        return new(id, (String(data, "status") ?? String(raw, "status") ?? (Results(raw, kind).Any() ? "completed" : "pending")).ToLowerInvariant(), raw, headers);

        static string? JobId(JsonElement body) => String(body, "id") ?? String(body, "task_id") ?? String(body, "taskId");
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 256 } && id.IndexOfAny(['/', '\\', '?', '#', '%']) < 0
        && id is not ("." or "..") && id.All(ch => !char.IsControl(ch) && !char.IsWhiteSpace(ch));

    private string Error(Job job)
    {
        var data = Property(job.Body, "data");
        return ProviderErrorText.Sanitize(ProviderErrorText.Message(Property(data, "error")) ?? ProviderErrorText.Message(Property(job.Body, "error"))
            ?? String(data, "fail_reason") ?? String(data, "failReason") ?? String(data, "message") ?? String(job.Body, "message"), [ApiKey()])
            ?? $"EvoLinkAI task {job.Status}.";
    }

    private static Dictionary<string, JsonElement> Metadata(Job current, Job? started = null)
        => NativeMediaOptions.Metadata(Id, new { taskId = current.Id, status = current.Status, create = started?.Body,
            retrieve = current.Body, createHeaders = started?.Headers, retrieveHeaders = current.Headers });

    private static IEnumerable<MediaResult> Results(JsonElement root, string kind)
        => new[] { Property(root, "data"), root }.SelectMany(value => ReadResults(value, kind, 0)).DistinctBy(result => result.Data, StringComparer.Ordinal);

    private static IEnumerable<MediaResult> ReadResults(JsonElement value, string kind, int depth)
    {
        if (depth > 8) yield break;
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
        {
            yield return new(text);
            yield break;
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                foreach (var result in ReadResults(item, kind, depth + 1)) yield return result;
        }
        if (value.ValueKind != JsonValueKind.Object) yield break;
        foreach (var key in new[] { kind + "_url", kind + "Url", "url", "download_url", "downloadUrl", "b64_json", "base64", kind + "_base64", "data" })
            if (String(value, key) is { Length: > 0 } content)
            {
                yield return new(content, String(value, "mime_type") ?? String(value, "mimeType") ?? String(value, "content_type")
                    ?? String(value, "contentType") ?? String(value, "media_type") ?? String(value, "mediaType")
                    ?? String(value, "format") ?? String(value, "output_format"));
                yield break;
            }
        foreach (var field in new[] { "results", "result", "output", "outputs", "files", "content", kind, kind + "s" })
            foreach (var result in ReadResults(Property(value, field), kind, depth + 1)) yield return result;
    }

    private async Task<string> UploadAsync(string? input, string mime, string? name, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (Uri.TryCreate(input, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" && url.UserInfo.Length == 0) return input!;
        if (string.IsNullOrEmpty(input)) throw new ProviderRequestException("EvoLinkAI requires a URL or inline media.");
        if (!input.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) input = $"data:{mime};base64,{input}";
        var comma = input.IndexOf(',');
        if (comma <= 5 || !input[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) || input.Length == comma + 1)
            throw new ProviderRequestException("Invalid EvoLinkAI media data URL.");
        if (input.Length - 1L - comma > ((ImageLimit + 2L) / 3) * 4) throw new ProviderRequestException("EvoLinkAI media input is too large.", 413);
        if (!System.Buffers.Text.Base64.IsValid(input.AsSpan(comma + 1))) throw new ProviderRequestException("Invalid EvoLinkAI base64 media input.");
        using var client = CreateClient(Uploads);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "files/upload/base64", new { base64_data = input, file_name = name },
            Bearer(ApiKey()), headers, Json, ct);
        var data = Property(raw, "data");
        var result = String(raw, "file_url") ?? String(raw, "url") ?? String(data, "file_url") ?? String(data, "fileUrl")
            ?? String(data, "download_url") ?? String(data, "downloadUrl") ?? String(data, "url");
        return PublicMediaDelivery.RequirePublicHttpsUri(result).AbsoluteUri;
    }

    private static async Task<(string Data, string Mime)> OutputAsync(HttpClient delivery, string output, string fallback, int remaining, CancellationToken ct)
    {
        if (output.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            return await PublicMediaDelivery.DownloadAsync(delivery, output, fallback, remaining, ct);
        var (data, mime) = (output, fallback);
        if (output.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = output.IndexOf(',');
            if (comma <= 12 || !output[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw new JsonException("Invalid EvoLinkAI result data URL.");
            mime = output[5..(comma - 7)];
            data = output[(comma + 1)..];
        }
        if (!mime.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase))
            throw new JsonException("Unexpected EvoLinkAI result media type.");
        if (data.Length > ((remaining + 2L) / 3) * 4) throw new ProviderRequestException("EvoLinkAI output exceeds the inline size limit.", 413);
        try
        {
            var bytes = Convert.FromBase64String(data);
            if (bytes.Length == 0) throw new JsonException("EvoLinkAI returned empty media.");
            if (bytes.Length > remaining) throw new ProviderRequestException("EvoLinkAI output exceeds the inline size limit.", 413);
            return (Convert.ToBase64String(bytes), mime.ToLowerInvariant());
        }
        catch (FormatException ex) { throw new JsonException("EvoLinkAI returned invalid base64 media.", ex); }
    }
}
