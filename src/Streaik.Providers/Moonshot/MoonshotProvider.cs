using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed class MoonshotProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "/anthropic/v1/messages")
{
    internal const string Id = "moonshot";
    internal const string AgentPrefix = "agent/";
    private const string Version = "2026-09-01-beta";
    private static readonly TimeSpan RetryBudget = TimeSpan.FromSeconds(65);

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
                if (model.Id is "kimi-k2.6" or "kimi-k2.7-code" or "kimi-k2.7-code-highspeed" or "kimi-k3" or "kimi-k3.1-pro")
                    model.Type = "language";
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

    internal IAsyncEnumerable<JsonElement> OfficialEnvironmentsAsync(CancellationToken ct, Func<AgentRetry, Task>? retry = null)
        => ListAsync("environments?official_only=true", optional: false, ct, retry);

    private async IAsyncEnumerable<JsonElement> ListAsync(string path, bool optional, [EnumeratorCancellation] CancellationToken ct,
        Func<AgentRetry, Task>? retry = null)
    {
        string? token = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var page = await SendAsync(HttpMethod.Get, path + (token is null ? "" :
                (path.Contains('?') ? "&" : "?") + "page_token=" + Uri.EscapeDataString(token)),
                optional ? "list_agents" : "list_environments", ct, retry);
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

    internal Task<JsonElement> GetEnvironmentAsync(string id, CancellationToken ct, Func<AgentRetry, Task>? retry = null)
        => SendAsync(HttpMethod.Get, "environments/" + Segment(id), "get_environment", ct, retry);

    internal Task<JsonElement> GetSessionAsync(string id, CancellationToken ct, Func<AgentRetry, Task>? retry = null, bool backoff = true)
        => SendAsync(HttpMethod.Get, SessionPath(id), "get_session", ct, retry, backoff: backoff);

    internal Task<JsonElement> CreateSessionAsync(JsonElement body, CancellationToken ct, Func<AgentRetry, Task>? retry = null)
        => SendAsync(HttpMethod.Post, "sessions", "create_session", ct, retry, body);

    internal Task<JsonElement> SendEventsAsync(string id, JsonElement body, CancellationToken ct, Func<AgentRetry, Task>? retry = null,
        string? submissionKey = null, bool backoff = true)
        => SendAsync(HttpMethod.Post, SessionPath(id) + "/events", "send_events", ct, retry, body, submissionKey, backoff);

    internal Task<JsonElement> ListSessionFilesAsync(string id, string directory, CancellationToken ct, Func<AgentRetry, Task>? retry)
        => SendAsync(HttpMethod.Get, SessionPath(id) + "/filesystem" + (directory.Length == 0 ? "" : "?prefix=" + Uri.EscapeDataString(directory)),
            "list_session_files", ct, retry);

    internal Task<T> ReadSessionFileAsync<T>(string id, string path, Func<HttpResponseMessage, Task<T>> read, CancellationToken ct, Func<AgentRetry, Task>? retry)
        => ReadDownloadAsync(SessionPath(id) + "/filesystem/raw?path=" + Uri.EscapeDataString(path), "download_session_file", read, ct, retry);

    internal Task<JsonElement> GetArtifactAsync(string id, string version, CancellationToken ct, Func<AgentRetry, Task>? retry)
        => SendAsync(HttpMethod.Get, "artifacts/" + Segment(id) + "?version=" + Uri.EscapeDataString(version), "get_artifact", ct, retry);

    internal Task<T> ReadArtifactAsync<T>(string id, string version, Func<HttpResponseMessage, Task<T>> read, CancellationToken ct, Func<AgentRetry, Task>? retry)
        => ReadDownloadAsync("artifacts/" + Segment(id) + "/content?version=" + Uri.EscapeDataString(version), "download_artifact", read, ct, retry);

    private async Task<T> ReadDownloadAsync<T>(string path, string operation, Func<HttpResponseMessage, Task<T>> read,
        CancellationToken ct, Func<AgentRetry, Task>? retry)
    {
        using var client = CreateClient();
        using var response = await SendAgentAsync(client, HttpMethod.Get, path, "*/*", operation, ct, retry);
        if (response.StatusCode != HttpStatusCode.OK) throw new JsonException("Expected Kimi file content.");
        return await read(response);
    }

    internal async IAsyncEnumerable<AgentFrame> StreamEventsAsync(string id, string cursor, bool deltas, [EnumeratorCancellation] CancellationToken ct,
        Func<AgentRetry, Task>? retry = null)
    {
        using var client = CreateClient();
        var path = SessionPath(id) + "/events/stream?cursor=" + Uri.EscapeDataString(cursor) + (deltas ? "&include_deltas=true" : "");
        using var response = await SendAgentAsync(client, HttpMethod.Get, path, "text/event-stream", "stream_events", ct, retry);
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
    internal sealed record AgentRetry(string Operation, int Attempt, TimeSpan Delay);

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, string operation, CancellationToken ct,
        Func<AgentRetry, Task>? retry, JsonElement? body = null, string? submissionKey = null, bool backoff = true)
    {
        using var client = CreateClient();
        var bytes = body is { } value ? JsonSerializer.SerializeToUtf8Bytes(value, Json) : null;
        using var response = await SendAgentAsync(client, method, path, "application/json", operation, ct, retry, bytes,
            bytes is null ? null : submissionKey ?? Guid.NewGuid().ToString("N"), backoff);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private async Task<HttpResponseMessage> SendAgentAsync(HttpClient client, HttpMethod method, string path, string accept, string operation,
        CancellationToken ct, Func<AgentRetry, Task>? retry, byte[]? body = null, string? idempotencyKey = null, bool backoff = true)
    {
        var waited = TimeSpan.Zero;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = AgentRequest(method, path, accept);
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                request.Headers.Add("Idempotency-Key", idempotencyKey!);
            }
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode) return response;
            TimeSpan delay;
            using (response)
            {
                if (response.StatusCode != HttpStatusCode.TooManyRequests)
                    await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);

                var rate = response.Headers.RetryAfter;
                try { await response.Content.LoadIntoBufferAsync(64 * 1024, ct); }
                catch (HttpRequestException) when (!ct.IsCancellationRequested) { response.EnsureSuccessStatusCode(); }
                JsonElement error = default;
                try { error = Property(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), "error"); }
                catch (JsonException) { /* An untyped 429 isn't evidence of a temporary Kimi limit. */ }
                if (String(error, "type") == "exceeded_current_quota_error")
                    throw new UpstreamHttpException(response.StatusCode, "Kimi Hosted Agents quota or budget is exhausted. Check the provider account before retrying.");
                var hint = rate?.Delta ?? rate?.Date - DateTimeOffset.UtcNow;
                delay = hint is { } native && native >= TimeSpan.Zero ? native : TimeSpan.FromSeconds(1 << (attempt - 1));
                if (!IsTemporaryRateLimit(error))
                    await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
                if (!backoff || attempt > 3 || delay > RetryBudget - waited)
                    throw new UpstreamHttpException(response.StatusCode, "Kimi Hosted Agents is rate-limited. Wait before retrying.");
            }
            waited += delay;
            if (retry is not null) await retry(new(operation, attempt, delay));
            await Task.Delay(delay, ct);
        }
    }

    internal static bool IsTemporaryRateLimit(JsonElement error) => String(error, "type") == "rate_limit_reached_error";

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
