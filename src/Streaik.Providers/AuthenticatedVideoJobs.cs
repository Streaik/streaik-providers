using System.Net.Http.Json;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers;

// Both APIs serve MP4 from the authenticated job API, not a provider-supplied delivery URL.
internal static class AuthenticatedVideoJobs
{
    internal static async Task<VideoOperationStartResult> StartAsync(HttpClient client, string provider, string key, string path,
        VideoRequest request, Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeMediaOptions.Set(body, "model", request.Model);
        if (!string.IsNullOrEmpty(request.Prompt)) Default(body, "prompt", request.Prompt);
        using var response = await SendAsync(client, HttpMethod.Post, path, JsonContent.Create(body), "Bearer", key, headers, ct,
            error => String(Property(error, "error"), "code"));
        var job = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var id = String(job, "id");
        if (!ValidId(id)) throw new JsonException("Invalid video job ID.");
        return new() { Operation = id!, Warnings = [], ProviderMetadata = NativeMediaOptions.Metadata(provider, NativeMediaOptions.SafeResult(job, key)),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    internal static async Task<VideoOperationStatusResult> PollAsync(HttpClient client, string provider, string key, string id,
        string path, string content, string success, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidId(id)) throw new ProviderRequestException("Invalid video job ID.");
        using var response = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, ct);
        var job = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (String(job, "id") is { } returned && returned != id) throw new JsonException("Mismatched video job ID.");
        var status = String(job, "status") ?? throw new JsonException("Missing video job status.");
        VideoOperationStatusResult result;
        decimal? cost = null;
        if (status == success)
        {
            using var download = await SendAsync(client, HttpMethod.Get, content, null, "Bearer", key, headers, ct);
            if (download.Content.Headers.ContentType?.MediaType is not (null or "video/mp4" or "application/octet-stream"))
                throw new IOException("Expected MP4 video content.");
            await using var stream = await download.Content.ReadAsStreamAsync(ct);
            result = Completed(await BoundedBase64Async(stream, InlineLimit, ct), "video/mp4");
            if (provider == AIANDProvider.Id) cost = AIANDProvider.Usd(String(job, "currency"), Property(job, "cost").ToString());
        }
        else if (status is "failed" or "canceled") result = new VideoOperationErrorResult { Error = Failure(job, key, $"Video generation {status}.") };
        else result = new VideoOperationPendingResult();
        result.ProviderMetadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(provider, NativeMediaOptions.SafeResult(job, key)), cost);
        result.Response = new() { ModelId = String(job, "model") ?? "", Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        return result;
    }
}
