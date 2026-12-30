using System.Net;
using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Poll only a provider-selected route on the original authenticated client. Never retry a submission.
internal static class InferenceJob
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinimumDelay = TimeSpan.FromMilliseconds(100);
    internal sealed record Snapshot(JsonElement Body, Dictionary<string, string> Headers, string? MediaType);

    internal static async Task<Snapshot> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var type = response.Content.Headers.ContentType?.MediaType;
        var body = type is "text/plain" or "text/vtt" or "application/x-subrip"
            ? JsonSerializer.SerializeToElement(await response.Content.ReadAsStringAsync(ct), Json)
            : await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return new(body, NativeHttp.SafeResponseMetadataHeaders(response), type);
    }

    internal static async Task<Snapshot> WaitAsync(HttpClient client, HttpResponseMessage accepted, string provider,
        string key, IReadOnlyDictionary<string, string> headers, Func<string, string> path, string completed,
        TimeSpan interval, CancellationToken ct)
    {
        var job = await NativeHttp.ReadAsync<JsonElement>(accepted, Json, ct);
        var id = String(job, "id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException($"Invalid {provider} job ID.");
        return await WaitAsync(client, accepted, provider, key, headers, path(Uri.EscapeDataString(id!)), completed, interval, ct);
    }

    internal static async Task<Snapshot> WaitAsync(HttpClient client, HttpResponseMessage accepted, string provider,
        string key, IReadOnlyDictionary<string, string> headers, string route, string completed, TimeSpan interval, CancellationToken ct,
        string? apiKeyHeader = null, bool requireStatus = false, TimeSpan? waitLimit = null,
        TimeSpan? maximumInterval = null, Func<JsonElement, ProviderRequestException>? failure = null,
        TimeSpan? minimumInterval = null, bool retryServerErrors = false)
    {
        var timeout = waitLimit ?? WaitLimit;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);
        var token = budget.Token;
        var retry = accepted.Headers.RetryAfter;
        try
        {
            while (true)
            {
                var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow ?? interval;
                if (minimumInterval is { } floor && delay < floor) delay = floor;
                await Task.Delay(delay < MinimumDelay ? MinimumDelay : delay > timeout ? timeout : delay, token);
                if (maximumInterval is { } maximum)
                    interval = TimeSpan.FromMilliseconds(Math.Min(maximum.TotalMilliseconds, interval.TotalMilliseconds * 2));
                using var request = new HttpRequestMessage(HttpMethod.Get, route);
                if (apiKeyHeader is null) request.Headers.Authorization = new("Bearer", key);
                else request.Headers.Add(apiKeyHeader, key);
                NativeHttp.ApplyHeaders(request, headers);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                retry = response.Headers.RetryAfter;
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable || retryServerErrors && (int)response.StatusCode >= 500) continue;
                await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, token);
                if (response.StatusCode == HttpStatusCode.Accepted) continue;
                var result = await ReadAsync(response, token);
                var status = String(result.Body, "status");
                if (requireStatus) status = status?.ToLowerInvariant();
                if (status == completed || !requireStatus && status is null) return result;
                if (status is "queued" or "running" or "processing" || requireStatus && status == "pending") continue;
                if (status is "failed" or "cancelled" or "canceled" or "expired")
                    throw failure?.Invoke(result.Body) ?? new ProviderRequestException(NativeVideoMedia.Failure(result.Body, key, $"{provider} inference failed."), 502);
                throw new JsonException($"Unexpected {provider} job status.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new ProviderRequestException($"{provider} inference did not complete within {(int)timeout.TotalMinutes} minutes.", 504);
        }
    }

    internal static string? TextMediaType(string? format) => format switch
    {
        "text" => "text/plain", "srt" => "application/x-subrip", "vtt" => "text/vtt", _ => null
    };

    internal static HttpResponseMessage TranscriptResponse(Snapshot result, string? format)
    {
        var raw = result.Body;
        var mediaType = TextMediaType(format) ?? result.MediaType;
        string content;
        if (mediaType is "text/plain" or "application/x-subrip" or "text/vtt")
        {
            content = raw.ValueKind == JsonValueKind.String ? raw.GetString()!
                : format == "text" ? String(raw, "text") ?? throw new JsonException("Missing transcript text.")
                : throw new JsonException("Missing formatted subtitles.");
        }
        else
        {
            if (String(raw, "text") is null) throw new JsonException("Missing transcript text.");
            content = raw.GetRawText();
            mediaType = "application/json";
        }
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, mediaType) };
        foreach (var (name, value) in result.Headers)
            if (!name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    internal static TranscriptionResponse Transcript(string provider, string model, string? language, Snapshot result)
    {
        var raw = result.Body;
        double? Number(JsonElement item, string name) => Property(item, name) is { ValueKind: JsonValueKind.Number } value
            && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
        return new()
        {
            Text = raw.ValueKind == JsonValueKind.String ? raw.GetString()! : String(raw, "text") ?? throw new JsonException("Missing transcript text."),
            Language = String(raw, "language") ?? language,
            DurationInSeconds = Number(raw, "duration_seconds") ?? Number(raw, "duration") ?? Number(Property(raw, "usage"), "seconds"),
            Segments = Array(Property(raw, "segments")).Where(segment => Number(segment, "start") is not null && Number(segment, "end") is not null)
                .Select(segment => new TranscriptionSegment { Text = String(segment, "text") ?? "", StartSecond = Number(segment, "start")!.Value, EndSecond = Number(segment, "end")!.Value }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(provider, raw),
            Response = new() { ModelId = String(raw, "model") ?? model, Timestamp = DateTime.UtcNow, Body = raw, Headers = result.Headers }
        };
    }
}
