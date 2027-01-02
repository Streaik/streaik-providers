using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Streaik.Providers;

internal static class NativeHttp
{
    internal static Action<HttpRequestHeaders> Bearer(string key) => headers => headers.Authorization = new("Bearer", key);

    public static async Task<T> GetAsync<T>(HttpClient client, string path, Action<HttpRequestHeaders> authenticate, CancellationToken ct,
        JsonSerializerOptions? json = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        authenticate(request.Headers);
        using var response = await SendAsync(client, request, ct);
        return await ReadAsync<T>(response, json ?? JsonSerializerOptions.Web, ct);
    }

    public static async Task<TResult> PostAsync<TRequest, TResult>(HttpClient client, string path, TRequest body,
        Action<HttpRequestHeaders> auth, IReadOnlyDictionary<string, string> headers, JsonSerializerOptions json, CancellationToken ct,
        Action<object, HttpResponseMessage>? observe = null, Func<JsonElement, string?>? errorCode = null)
    {
        using var request = Post(path, body, auth, headers, json, "application/json");
        using var response = await SendAsync(client, request, ct, errorCode: errorCode);
        var result = await ReadAsync<TResult>(response, json, ct);
        if (result is not null) observe?.Invoke(result, response);
        return result;
    }

    internal static async Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostJsonAsync<T>(HttpClient client, string path, T body,
        Action<HttpRequestHeaders> auth, IReadOnlyDictionary<string, string> headers, JsonSerializerOptions json, CancellationToken ct,
        Func<JsonElement, string?>? errorText = null, Func<JsonElement, string?>? errorCode = null)
    {
        using var request = Post(path, body, auth, headers, json, "application/json");
        using var response = await SendAsync(client, request, ct, errorText, errorCode);
        var result = await ReadAsync<JsonElement>(response, json, ct);
        // Adapters still need native billing headers internally. Only expose allowlisted metadata to callers.
        return (result, ResponseHeaders(response, request));
    }

    private static Dictionary<string, string?> ResponseHeaders(HttpResponseMessage response, HttpRequestMessage? request)
    {
        var credentials = request?.Headers.Where(header => ProviderErrorText.IsCredentialHeader(header.Key)
                && !header.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase))
            .SelectMany(header => header.Value).SelectMany(ProviderErrorText.CredentialValues)
            .Where(value => !string.IsNullOrWhiteSpace(value)).ToArray() ?? [];
        var responseHeaders = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            if (name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                || name.Equals("X-Api-Key", StringComparison.OrdinalIgnoreCase)) continue;
            var value = string.Join(", ", values);
            if (!credentials.Any(secret => value.Contains(secret, StringComparison.Ordinal))) responseHeaders[name] = value;
        }
        return responseHeaders;
    }

    private static bool PublicHeader(string name) => name.ToLowerInvariant() is "content-type" or "date" or "retry-after" or "request-id"
            or "x-request-id" or "x-nebius-request-id" or "x-nomic-request-id" or "x-correlation-id"
            or "x-goog-request-id" or "x-mistral-request-id" or "openai-processing-ms" or "openai-version"
            or "x-ratelimit-limit" or "x-ratelimit-remaining" or "x-ratelimit-reset"
            or "x-ratelimit-limit-requests" or "x-ratelimit-remaining-requests" or "x-ratelimit-reset-requests"
            or "x-ratelimit-limit-tokens" or "x-ratelimit-remaining-tokens" or "x-ratelimit-reset-tokens";

    internal static Dictionary<string, string?> SafeResponseMetadataHeaders(Dictionary<string, string?> headers)
        => headers.Where(pair => PublicHeader(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    internal static Dictionary<string, string> SafeResponseMetadataHeaders(HttpResponseMessage response)
        => SafeResponseMetadataHeaderValues(ResponseHeaders(response, response.RequestMessage));

    internal static Dictionary<string, string> SafeResponseMetadataHeaderValues(Dictionary<string, string?> headers)
        => SafeResponseMetadataHeaders(headers).Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase);

    public static async IAsyncEnumerable<TEvent> StreamAsync<TRequest, TEvent>(HttpClient client, string path, TRequest body,
        Action<HttpRequestHeaders> auth, IReadOnlyDictionary<string, string> headers, JsonSerializerOptions json,
        Func<TEvent, bool> terminal, [EnumeratorCancellation] CancellationToken ct, Func<bool>? endOnKeepaliveOrEof = null,
        Action<object, HttpResponseMessage>? observe = null, Func<JsonElement, string?>? errorCode = null,
        Action<string, HttpResponseMessage>? observeComment = null)
    {
        using var request = Post(path, body, auth, headers, json, "text/event-stream");
        using var response = await SendAsync(client, request, ct, errorCode: errorCode);
        await foreach (var part in ReadSseAsync(response, json, terminal, ct, endOnKeepaliveOrEof, observeComment))
        {
            if (part is not null) observe?.Invoke(part, response);
            yield return part;
        }
    }

    internal static async IAsyncEnumerable<TEvent> ReadSseAsync<TEvent>(HttpResponseMessage response, JsonSerializerOptions json,
        Func<TEvent, bool> terminal, [EnumeratorCancellation] CancellationToken ct, Func<bool>? endOnKeepaliveOrEof = null,
        Action<string, HttpResponseMessage>? observeComment = null)
    {
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new HttpRequestException("Expected an upstream event stream.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var data = new List<string>();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith(':'))
            {
                if (data.Count == 0 && endOnKeepaliveOrEof?.Invoke() == true) yield break;
                observeComment?.Invoke(line[1..].TrimStart(), response);
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal)) { data.Add(line[5..].TrimStart(' ')); continue; }
            if (line.Length != 0 || data.Count == 0) continue;
            var payload = string.Join('\n', data);
            data.Clear();
            if (payload == "[DONE]") yield break;
            var value = JsonSerializer.Deserialize<TEvent>(payload, json) ?? throw new JsonException("Missing upstream event.");
            yield return value;
            if (terminal(value)) yield break;
        }
        if (endOnKeepaliveOrEof?.Invoke() == true) yield break;
        throw new IOException("The upstream did not send a terminal event.");
    }

    // Some native APIs use the SSE event name rather than a field in their JSON envelope.
    internal static async IAsyncEnumerable<(string? Event, string Data)> ReadNamedSseAsync(HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var frame in ReadSseFramesAsync(response, ct)) yield return (frame.Event, frame.Data);
    }

    internal static async IAsyncEnumerable<(string? Event, string? Id, string Data)> ReadSseFramesAsync(HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken ct, bool dispatchTrailingFrame = true, Action<string>? observeComment = null)
    {
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new HttpRequestException("Expected an upstream event stream.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var data = new List<string>();
        string? name = null;
        string? id = null;
        var size = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal)) name = line[6..].TrimStart(' ');
            else if (line.StartsWith("id:", StringComparison.Ordinal) && !line.Contains('\0')) id = line[3..].TrimStart(' ');
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if ((size += line.Length) > 16 * 1024 * 1024) throw new IOException("Upstream event exceeds the size limit.");
                data.Add(line[5..].TrimStart(' '));
            }
            else if (line.StartsWith(':')) observeComment?.Invoke(line[1..].TrimStart());
            else if (line.Length == 0)
            {
                if (data.Count > 0) yield return (name, id, string.Join('\n', data));
                data.Clear();
                size = 0;
                name = null;
                id = null;
            }
        }
        if (dispatchTrailingFrame && data.Count > 0) yield return (name, id, string.Join('\n', data));
    }

    internal static HttpRequestMessage Post<T>(string path, T body, Action<HttpRequestHeaders> auth,
        IReadOnlyDictionary<string, string> headers, JsonSerializerOptions json, string accept)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: json) };
        try
        {
            auth(request.Headers);
            request.Headers.Accept.ParseAdd(accept);
            ApplyHeaders(request, headers);
            return request;
        }
        catch { request.Dispose(); throw; }
    }

    internal static void ApplyHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string> headers)
    {
        foreach (var (name, value) in headers)
            if (!request.Headers.Contains(name)) request.Headers.TryAddWithoutValidation(name, value);
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct,
        Func<JsonElement, string?>? errorText = null, Func<JsonElement, string?>? errorCode = null, bool allowPlainText = false)
    {
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            await EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct, errorText, errorCode, allowPlainText);
            throw new HttpRequestException("Unexpected upstream response.");
        }
    }

    internal static async Task EnsureSuccessAsync(HttpResponseMessage response, HttpRequestMessage request,
        HttpRequestHeaders defaultHeaders, CancellationToken ct, Func<JsonElement, string?>? errorText = null,
        Func<JsonElement, string?>? errorCode = null, bool allowPlainText = false)
    {
        if (response.IsSuccessStatusCode) return;
        string? nativeCode = null;
        if ((int)response.StatusCode >= 400 && await ProviderErrorText.ReadAsync(response, ct, errorCode is null ? errorText : Extract, allowPlainText) is { } message)
        {
            var credentials = request.Headers.Concat(defaultHeaders).Where(header => ProviderErrorText.IsCredentialHeader(header.Key))
                .SelectMany(header => header.Value).SelectMany(ProviderErrorText.CredentialValues);
            if (ProviderErrorText.Sanitize(message, credentials) is { } diagnostic)
                throw new UpstreamHttpException(response.StatusCode, diagnostic) { RetryAfter = response.Headers.RetryAfter?.ToString(),
                    NativeCode = nativeCode is { Length: > 0 and <= 100 } && nativeCode.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                        && ProviderErrorText.Sanitize(nativeCode, credentials) == nativeCode ? nativeCode : null };
        }
        if (response.Headers.RetryAfter is { } retryAfter && (int)response.StatusCode >= 400)
            throw new UpstreamHttpException(response.StatusCode, "The upstream provider rejected the request.") { RetryAfter = retryAfter.ToString() };
        response.EnsureSuccessStatusCode();

        string? Extract(JsonElement body)
        {
            nativeCode = errorCode!(body);
            return errorText?.Invoke(body) ?? ProviderErrorText.FromJson(body) ?? nativeCode;
        }
    }

    internal static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonSerializerOptions json, CancellationToken ct)
        => await response.Content.ReadFromJsonAsync<T>(json, ct) ?? throw new JsonException("Missing upstream JSON.");
}
