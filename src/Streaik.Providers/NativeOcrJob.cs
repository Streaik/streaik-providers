using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Request-local waiting for OCR APIs that don't offer the completed result in their submission response.
internal static class NativeOcrJob
{
    private const int MaxReads = 64;

    internal static async Task<T> WithinRequestAsync<T>(string provider, Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        try { return await run(budget.Token); }
        // HttpClient can also time out an individual request before the overall budget runs out.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw TimedOut(provider); }
    }

    // The path is built by the adapter, never taken from an upstream URL or Location header.
    internal static async Task<JsonElement> PollAsync(HttpClient client, string path, Action<HttpRequestHeaders> auth,
        string provider, Func<JsonElement, JsonElement?> completed, CancellationToken ct,
        bool retryNotReady = false, bool plainTextErrors = false, Func<JsonElement, string?>? errorCode = null)
    {
        var backoff = TimeSpan.FromMilliseconds(500);
        for (var attempt = 1; attempt <= MaxReads; attempt++)
        {
            TimeSpan delay;
            using (var request = new HttpRequestMessage(HttpMethod.Get, path))
            {
                auth(request.Headers);
                request.Headers.Accept.ParseAdd("application/json");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                var retry = response.Headers.RetryAfter;
                delay = retry?.Delta ?? (retry?.Date is { } date ? date - DateTimeOffset.UtcNow : backoff);
                if (delay < backoff) delay = backoff;

                var transient = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    || retryNotReady && response.StatusCode == HttpStatusCode.Conflict;
                if (!transient || attempt == MaxReads)
                {
                    await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct,
                        errorCode: errorCode, allowPlainText: plainTextErrors);
                    var state = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
                    if (completed(state) is { } result) return result;
                }
            }
            if (attempt == MaxReads) break;
            // A provider can ask us to wait longer than our backoff; the overall request deadline still wins.
            await Task.Delay(delay < TimeSpan.FromMinutes(5) ? delay : TimeSpan.FromMinutes(5), ct);
            backoff = TimeSpan.FromMilliseconds(Math.Min(backoff.TotalMilliseconds * 2, 5000));
        }
        throw TimedOut(provider);
    }

    internal static bool IsPathSegment(string? value) => value is { Length: > 0 and <= 200 } && value is not ("." or "..")
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~');

    internal static string RequireReference(JsonElement raw, string field, string provider) => String(raw, field) is { } id && IsPathSegment(id)
        ? id : throw new JsonException($"{provider} did not return a valid {field}.");

    internal static UpstreamHttpException Failure(HttpStatusCode status, string fallback, string key,
        string? message, string? code = null, string? sourceUrl = null) => new(status,
            ProviderErrorText.Sanitize(message, sourceUrl is null ? [key] : [key, sourceUrl]) ?? fallback)
        {
            NativeCode = code is { Length: > 0 and <= 100 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ':')
                && ProviderErrorText.Sanitize(code, [key]) == code ? code : null
        };

    private static UpstreamHttpException TimedOut(string provider) => new(HttpStatusCode.GatewayTimeout, $"{provider} did not finish within the request budget.");
}
