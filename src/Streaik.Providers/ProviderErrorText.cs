using System.Net;
using System.Text.Json;
using Streaik.Responses;

namespace Streaik.Providers;

// The exception message stays generic for callers and logs. Only the gateway
// deliberately exposes the separately validated diagnostic in its error envelope.
internal sealed class UpstreamHttpException(HttpStatusCode status, string diagnostic, UpstreamRetryHint? retry = null)
    : HttpRequestException("The upstream provider rejected the request.", null, status)
{
    internal string Diagnostic { get; } = diagnostic;
    internal UpstreamRetryHint? Retry { get; } = retry;
    internal string? RetryAfter { get; init; }
    internal string? NativeCode { get; init; }
}

internal sealed record UpstreamRetryHint(bool ShouldRetry, string Code, long? DelayMilliseconds = null);

internal static partial class ProviderErrorText
{
    private const int MaxBodyBytes = 16 * 1024;

    internal static async Task<string?> ReadAsync(HttpResponseMessage response, CancellationToken ct,
        Func<JsonElement, string?>? extract = null, bool allowPlainText = false)
    {
        var content = response.Content;
        var mediaType = content.Headers.ContentType?.MediaType;
        var plainText = allowPlainText && string.Equals(mediaType, "text/plain", StringComparison.OrdinalIgnoreCase);
        if (content.Headers.ContentLength > MaxBodyBytes || !plainText && (mediaType is null
            || !(mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))) return null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var stream = await content.ReadAsStreamAsync(deadline.Token);
            var bytes = new byte[MaxBodyBytes + 1];
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, deadline.Token);
            if (count > MaxBodyBytes) return null;
            if (plainText) return System.Text.Encoding.UTF8.GetString(bytes, 0, count);
            using var document = JsonDocument.Parse(bytes.AsMemory(0, count));
            return extract is null ? FromJson(document.RootElement) : extract(document.RootElement);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is IOException or HttpRequestException or JsonException or OperationCanceledException)
        {
            return null; // Do not replace an upstream HTTP status with a body-read error.
        }
    }

    internal static string? FromJson(JsonElement root)
    {
        var detail = Property(root, "detail");
        return Message(Property(root, "error")) ?? Message(root) ?? Message(detail) ?? ReadString(detail);
    }

    internal static string? Message(JsonElement error) => ReadString(Property(error, "message"));
    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    internal static string? ReadString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null; }
        catch (InvalidOperationException) { return null; } // Invalid UTF-8 or an unpaired Unicode escape.
    }

    internal static bool IsCredentialHeader(string name) => ResponseErrorDiagnostics.IsCredentialHeader(name)
        || name.Equals("LUNAROUTE-API-KEY", StringComparison.OrdinalIgnoreCase)
        || name.Equals("X-API-Key-ID", StringComparison.OrdinalIgnoreCase) || name.Equals("xi-api-key", StringComparison.OrdinalIgnoreCase);
    internal static IEnumerable<string> CredentialValues(string header) => ResponseErrorDiagnostics.CredentialValues(header);
    internal static string? Sanitize(string? message, IEnumerable<string> credentials) => ResponseErrorDiagnostics.Sanitize(message, credentials);
}
