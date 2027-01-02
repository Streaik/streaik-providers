using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed class MoonshotProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "/anthropic/v1/messages")
{
    internal const string Id = "moonshot";
    internal const string AgentPrefix = "agent/";
    private const string Version = "2026-09-01-beta";

    protected override ModelPricing? Pricing(JsonElement model)
        => Property(model, "pricing") is { ValueKind: JsonValueKind.Object } pricing
            && Property(pricing, "input").ValueKind is JsonValueKind.Number or JsonValueKind.String
            && Property(pricing, "output").ValueKind is JsonValueKind.Number or JsonValueKind.String
                ? pricing.Deserialize<ModelPricing>(Json) : null;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await using (var models = base.ListModelsAsync(ct).GetAsyncEnumerator(ct))
            while (await MoveNextOptionalAsync(models, ct))
            {
                var model = models.Current;
                if (model.Id.StartsWith(AgentPrefix, StringComparison.Ordinal)) continue;
                if (Regex.IsMatch(model.Id, @"^kimi(?:[.-]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
                    model.Type.Trim().ToLowerInvariant() is "" or "model" or "unknown" or "other" or "language")
                {
                    model.Type = "language";
                    // Moonshot documents a 1M context for K3, not a maximum output length.
                    if (Regex.IsMatch(model.Id, @"^kimi-k3(?:[.-]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        model.ContextWindow ??= 1_048_576;
                }
                yield return model;
            }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        await using var agents = ListAsync("agents", optional: true, ct).GetAsyncEnumerator(ct);
        while (await MoveNextOptionalAsync(agents, ct))
        {
            var agent = agents.Current;
            if (String(agent, "id") is not { Length: > 0 } id || !ids.Add(id) || String(agent, "archived_at") is not null) continue;
            yield return new Model
            {
                Id = AgentPrefix + id, Name = String(agent, "name") ?? id, Type = "language", OwnedBy = Id,
                Description = String(agent, "description") ?? "Kimi Hosted Agent", Created = ProviderModelJson.ReadCreated(agent), Tags = ["agent", "steering"]
            };
        }
    }

    private static async Task<bool> MoveNextOptionalAsync<T>(IAsyncEnumerator<T> items, CancellationToken ct)
    {
        try { return await items.MoveNextAsync(); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or JsonException or OperationCanceledException)
        { return false; } // Hosted Agents may not be enabled for an inference key.
    }

    internal IAsyncEnumerable<JsonElement> OfficialEnvironmentsAsync(CancellationToken ct)
        => ListAsync("environments?official_only=true", optional: false, ct);

    private async IAsyncEnumerable<JsonElement> ListAsync(string path, bool optional, [EnumeratorCancellation] CancellationToken ct)
    {
        string? token = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var page = await SendAsync(HttpMethod.Get, path + (token is null ? "" :
                (path.Contains('?') ? "&" : "?") + "page_token=" + Uri.EscapeDataString(token)),
                ct);
            if (Property(page, "items") is not { ValueKind: JsonValueKind.Array } items)
                throw new JsonException("Kimi returned an invalid listing.");
            foreach (var item in items.EnumerateArray()) yield return item;
            token = String(page, "next_page_token");
            if (token is { Length: > 0 } && !seen.Add(token))
            {
                if (optional) yield break;
                throw new JsonException("Kimi returned a repeated pagination token.");
            }
        } while (!string.IsNullOrEmpty(token));
    }

    internal Task<JsonElement> GetEnvironmentAsync(string id, CancellationToken ct)
        => SendAsync(HttpMethod.Get, "environments/" + Segment(id), ct);

    internal Task<JsonElement> GetSessionAsync(string id, CancellationToken ct)
        => SendAsync(HttpMethod.Get, SessionPath(id), ct);

    internal Task<JsonElement> CreateSessionAsync(JsonElement body, CancellationToken ct)
        => SendAsync(HttpMethod.Post, "sessions", ct, body);

    internal Task<JsonElement> SendEventsAsync(string id, JsonElement body, CancellationToken ct, string? submissionKey = null)
        => SendAsync(HttpMethod.Post, SessionPath(id) + "/events", ct, body, submissionKey);

    internal Task<JsonElement> ListSessionFilesAsync(string id, string directory, CancellationToken ct)
        => SendAsync(HttpMethod.Get, SessionPath(id) + "/filesystem" + (directory.Length == 0 ? "" : "?prefix=" + Uri.EscapeDataString(directory)),
            ct);

    internal Task<T> ReadSessionFileAsync<T>(string id, string path, Func<HttpResponseMessage, Task<T>> read, CancellationToken ct)
        => ReadDownloadAsync(SessionPath(id) + "/filesystem/raw?path=" + Uri.EscapeDataString(path), read, ct);

    internal Task<JsonElement> GetArtifactAsync(string id, string version, CancellationToken ct)
        => SendAsync(HttpMethod.Get, "artifacts/" + Segment(id) + "?version=" + Uri.EscapeDataString(version), ct);

    internal Task<T> ReadArtifactAsync<T>(string id, string version, Func<HttpResponseMessage, Task<T>> read, CancellationToken ct)
        => ReadDownloadAsync("artifacts/" + Segment(id) + "/content?version=" + Uri.EscapeDataString(version), read, ct);

    private async Task<T> ReadDownloadAsync<T>(string path, Func<HttpResponseMessage, Task<T>> read, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAgentAsync(client, HttpMethod.Get, path, "*/*", ct);
        if (response.StatusCode != HttpStatusCode.OK) throw new JsonException("Expected Kimi file content.");
        return await read(response);
    }

    internal async IAsyncEnumerable<AgentFrame> StreamEventsAsync(string id, string cursor, bool deltas, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var path = SessionPath(id) + "/events/stream?cursor=" + Uri.EscapeDataString(cursor) + (deltas ? "&include_deltas=true" : "");
        using var response = await SendAgentAsync(client, HttpMethod.Get, path, "text/event-stream", ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException("Expected a Kimi session event stream.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        string? name = null, position = null;
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal)) name = Field(line, 6);
            else if (line.StartsWith("id:", StringComparison.Ordinal)) position = Field(line, 3);
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length + line.Length > 16 * 1024 * 1024) throw new JsonException("Kimi session event is too large.");
                if (data.Length > 0) data.Append('\n');
                data.Append(Field(line, 5));
            }
            else if (line.Length == 0)
            {
                if (data.Length > 0) yield return new(name, position, JsonSerializer.Deserialize<JsonElement>(data.ToString()));
                name = position = null;
                data.Clear();
            }
        }

        static string Field(string line, int start) => line.Length > start && line[start] == ' ' ? line[(start + 1)..] : line[start..];
    }

    internal sealed record AgentFrame(string? Name, string? Cursor, JsonElement Event);

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, CancellationToken ct,
        JsonElement? body = null, string? submissionKey = null)
    {
        using var client = CreateClient();
        var bytes = body is { } value ? JsonSerializer.SerializeToUtf8Bytes(value, Json) : null;
        using var response = await SendAgentAsync(client, method, path, "application/json", ct, bytes,
            bytes is null ? null : submissionKey ?? Guid.NewGuid().ToString("N"));
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private async Task<HttpResponseMessage> SendAgentAsync(HttpClient client, HttpMethod method, string path, string accept,
        CancellationToken ct, byte[]? body = null, string? idempotencyKey = null)
    {
        using var request = AgentRequest(method, path, accept);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add("Idempotency-Key", idempotencyKey!);
        }
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var kind = await ProviderErrorText.ReadAsync(response, ct, root => AgentErrorKind(Property(root, "error")));
                var delay = AgentRetryDelay(response.Headers, DateTimeOffset.UtcNow);
                // A retry hint is sufficient for a read with no classifiable error body, but not for a write.
                if (kind is null && delay is not null && method == HttpMethod.Get) kind = "rate_limited";
                throw AgentLimit(response.StatusCode, kind, delay, method == HttpMethod.Get);
            }
            await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
            throw new HttpRequestException("Kimi returned an unexpected status.", null, response.StatusCode);
        }
    }

    internal static string? AgentErrorKind(JsonElement error)
    {
        var type = String(error, "type");
        var code = String(error, "code");
        if (IsQuota(type) || IsQuota(code)) return "quota_exceeded";
        return IsLimit(type) || IsLimit(code) ? "rate_limited" : type ?? code;

        static bool IsQuota(string? value) => value is "exceeded_current_quota_error" or "insufficient_quota" or "quota_exceeded"
            or "billing_error" or "billing_hard_limit_reached";
        static bool IsLimit(string? value) => value is "rate_limit_reached_error" or "rate_limit_exceeded" or "rate_limited" or "rate_limit_error";
    }

    internal static UpstreamHttpException AgentLimit(HttpStatusCode status, string? kind, long? delay = null, bool readOnly = true) => kind switch
    {
        "quota_exceeded" => new(status, "Kimi Hosted Agents quota or budget is exhausted. Check the provider account.", new(false, "quota_exceeded")),
        _ when status == HttpStatusCode.ServiceUnavailable && readOnly => new(status, "Kimi Hosted Agents is temporarily unavailable.", new(true, "provider_unavailable", delay)),
        _ when status == HttpStatusCode.ServiceUnavailable => new(status, "Kimi did not confirm the write. Check the session before retrying.", new(false, "write_outcome_unknown")),
        // Only a known rejection is safe for a write. An unclassified 429 can be a permanent account limit.
        "rate_limited" => new(status, "Kimi Hosted Agents is rate-limited. Wait before retrying.", new(true, "rate_limited", delay)),
        _ => new(status, "Kimi Hosted Agents rejected the request due to an unclassified limit. Check the provider account.", new(false, "unclassified_limit"))
    };

    private static long? AgentRetryDelay(HttpResponseHeaders headers, DateTimeOffset now)
    {
        if (Single("retry-after-ms") is { } ms && long.TryParse(ms, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var milliseconds)) return milliseconds;
        if (headers.RetryAfter is { } retry)
            return Milliseconds(retry.Delta ?? retry.Date - now);
        if (Single("X-RateLimit-Reset") is not { } reset) return null;
        // Accept absolute times, not ambiguous small integers/durations.
        if (reset.Length is 10 or 13 && long.TryParse(reset, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var epoch))
        {
            var date = reset.Length == 10 ? DateTimeOffset.FromUnixTimeSeconds(epoch) : DateTimeOffset.FromUnixTimeMilliseconds(epoch);
            return date >= now ? Milliseconds(date - now) : null;
        }
        return reset.Contains('T') && DateTimeOffset.TryParse(reset, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var absolute) && absolute >= now ? Milliseconds(absolute - now) : null;

        string? Single(string name) => headers.TryGetValues(name, out var values) && values.Take(2).ToArray() is [var value] ? value.Trim() : null;
        static long? Milliseconds(TimeSpan? duration) => duration is { } d ? (long)Math.Ceiling(Math.Max(0, d.TotalMilliseconds)) : null;
    }

    private HttpRequestMessage AgentRequest(HttpMethod method, string path, string accept)
    {
        var key = ApiKey();
        var request = new HttpRequestMessage(method, path);
        Bearer(key)(request.Headers);
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.Add("kimi-api-version", Version);
        return request;
    }

    private static string SessionPath(string id) => "sessions/" + Segment(id);
    private static string Segment(string id) => id is "." or ".." || string.IsNullOrWhiteSpace(id)
        ? throw new JsonException("Invalid Kimi resource ID.") : Uri.EscapeDataString(id);
}
