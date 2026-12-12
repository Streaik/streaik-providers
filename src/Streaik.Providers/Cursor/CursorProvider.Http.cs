using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Cursor;

internal sealed partial class CursorProvider
{
    private sealed record Frame(string? Event, string? Id, JsonElement Data, string? RetentionSeconds = null);

    private sealed class CursorHttp(HttpClient client, string key, IReadOnlyDictionary<string, string> headers)
    {
        internal Task<JsonElement> Get(string path, CancellationToken ct) => Send(HttpMethod.Get, path, null, ct);
        internal Task<JsonElement> Post(string path, object body, CancellationToken ct) => Send(HttpMethod.Post, path, body, ct);
        internal JsonElement Safe(JsonElement raw, params string[] assets) => NativeMediaOptions.SafeMediaResult(raw, key, assets);
        internal void CheckRepositoryLimit(CursorRepositoryLimit limit) => limit.Reserve(key);

        internal async Task<JsonElement> Send(HttpMethod method, string path, object? body, CancellationToken ct, bool retry = true)
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = Request(method, path);
                if (body is not null) request.Content = JsonContent.Create(body, options: Json);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (retry && method == HttpMethod.Get && attempt < 3 && (int)response.StatusCode is 429 or 500 or 502 or 503 or 504)
                {
                    var delay = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow
                        ?? TimeSpan.FromSeconds(1 << attempt);
                    response.Dispose();
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds, 100, 30_000)), ct);
                    continue;
                }
                await NativeHttp.EnsureSuccessAsync(response, request, request.Headers, ct);
                if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0) return Element(new { });
                await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, ct);
                var data = await response.Content.ReadAsStringAsync(ct);
                if (string.IsNullOrWhiteSpace(data)) return Element(new { });
                try { return JsonSerializer.Deserialize<JsonElement>(data, Json); }
                catch (JsonException) { return Element(new { body = data }); }
            }
        }

        internal async IAsyncEnumerable<Frame> Stream(string path, string? lastId, [EnumeratorCancellation] CancellationToken ct)
        {
            using var request = Request(HttpMethod.Get, path);
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (!string.IsNullOrEmpty(lastId))
            {
                if (lastId.Length > 1024 || lastId.Any(char.IsControl)) throw new ProviderRequestException("Invalid Cursor event ID.");
                request.Headers.Add("Last-Event-ID", lastId);
            }
            using var response = await NativeHttp.SendAsync(client, request, ct);
            if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException("Cursor returned no event stream.");
            var retention = response.Headers.TryGetValues("X-Cursor-Stream-Retention-Seconds", out var values) ? values.FirstOrDefault() : null;
            if (!int.TryParse(retention, out _)) retention = null;
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
            string? name = null, id = null;
            var buffer = new StringBuilder();
            while (true)
            {
                var line = await reader.ReadLineAsync(ct);
                if (string.IsNullOrEmpty(line))
                {
                    if (buffer.Length > 0)
                    {
                        var data = buffer.ToString();
                        if (data == "[DONE]") yield return new("done", id, Element(new { }), retention);
                        else yield return new(name ?? "message", id, JsonSerializer.Deserialize<JsonElement>(data, Json), retention);
                    }
                    if (line is null) yield break;
                    name = id = null;
                    buffer.Clear();
                    continue;
                }
                if (line[0] == ':') continue;
                var colon = line.IndexOf(':');
                var value = colon < 0 ? "" : line[(colon + 1)..];
                if (value.StartsWith(' ')) value = value[1..];
                switch (colon < 0 ? line : line[..colon])
                {
                    case "event" when value.Length <= 256: name = value; break;
                    case "id" when value.Length <= 1024 && !value.Any(char.IsControl): id = value; break;
                    case "data":
                        if (buffer.Length + (long)value.Length > 4 * 1024 * 1024) throw new JsonException("Cursor event exceeds the gateway limit.");
                        if (buffer.Length > 0) buffer.Append('\n');
                        buffer.Append(value);
                        break;
                }
            }
        }

        // Only used for explicitly selected token-issuance operations. Do not put their secrets in event metadata.
        internal JsonElement IssuedCredentials(JsonElement raw)
        {
            var copy = Copy(raw);
            return Element(RemoveCallerCredential(copy));
        }

        private JsonNode? RemoveCallerCredential(JsonNode? node)
        {
            if (node is JsonObject obj)
                foreach (var (name, value) in obj.ToArray())
                {
                    var rewritten = RemoveCallerCredential(value);
                    if (!ReferenceEquals(value, rewritten)) obj[name] = rewritten;
                }
            else if (node is JsonArray items)
                for (var i = 0; i < items.Count; i++)
                {
                    var value = items[i];
                    var rewritten = RemoveCallerCredential(value);
                    if (!ReferenceEquals(value, rewritten)) items[i] = rewritten;
                }
            else if (node is JsonValue value && value.TryGetValue<string>(out var text) && (text == key || key.Length >= 8 && text.Contains(key, StringComparison.Ordinal)))
                return JsonValue.Create("[redacted]");
            return node;
        }

        private HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, path);
            NativeHttp.ApplyHeaders(request, headers);
            request.Headers.Authorization = new("Bearer", key);
            return request;
        }
    }
}

// Cursor's repository-list endpoint is restricted to one call/minute and thirty/hour per caller key.
internal sealed class CursorRepositoryLimit
{
    private readonly Dictionary<string, Queue<DateTimeOffset>> requests = new(StringComparer.Ordinal);
    private DateTimeOffset nextSweep;

    internal void Reserve(string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        lock (requests)
        {
            var now = DateTimeOffset.UtcNow;
            var window = now.AddHours(-1);
            if (now >= nextSweep)
            {
                foreach (var (id, history) in requests.ToArray())
                    if (history.Last() <= window) requests.Remove(id);
                nextSweep = now.AddMinutes(5);
            }
            if (!requests.TryGetValue(hash, out var times)) requests[hash] = times = new();
            while (times.TryPeek(out var time) && time <= window) times.Dequeue();
            if (times.Count >= 30 || times.Count > 0 && times.Last() > now.AddMinutes(-1))
                throw new ProviderRequestException("Cursor repository listing is rate limited per API key.", 429);
            times.Enqueue(now);
        }
    }
}
