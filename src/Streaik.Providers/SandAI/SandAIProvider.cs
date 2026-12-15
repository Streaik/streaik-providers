using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers.SandAI;

public static class SandAIRegistration
{
    public static IServiceCollection AddSandAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SandAIProvider.Id, "https://api.sand.ai/");
        PublicMediaDelivery.AddClient(services, SandAIProvider.DeliveryClient);
        return services.AddProvider<SandAIProvider>(SandAIProvider.Id);
    }
}

internal sealed partial class SandAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, ILogger<SandAIProvider> log)
    : IVideoProvider, IModelListingProvider
{
    internal const string Id = "sandai";
    internal const string DeliveryClient = Id + "-assets";
    internal const string ModelId = "magi-2";
    internal const int PollSeconds = 10;
    private const string NativePath = "v2/generations";
    private const string ArkPath = "compatible/ark/api/v3/contents/generations/tasks";
    private const string AssetsPath = "v1/assets";

    private sealed record Job(string Id, string Model, bool Ark, string[] Assets);

    public async IAsyncEnumerable<Model> ListModelsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        yield return new() { Id = ModelId, Name = "Magi-2", OwnedBy = Id, Type = "video", Description = "1080p video generation from text and media references." };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (body, parts, ark) = Prepare(request);
        var key = RequiredKey(credentials, Id);
        using var api = clients.CreateClient(Id);
        using var delivery = clients.CreateClient(DeliveryClient);
        var owned = new List<string>();
        var mayHaveStarted = false;
        try
        {
            var content = new List<object>(parts.Count);
            foreach (var part in parts)
            {
                if (part.Family is null) { content.Add(new { type = "text", text = part.Value }); continue; }
                var assetId = part.Value.StartsWith("asset://", StringComparison.Ordinal) ? part.Value[8..]
                    : await UploadAsync(api, delivery, part, owned, key, headers, ct);
                var family = part.Family;
                if (ark)
                {
                    var type = family + "_url";
                    content.Add(new Dictionary<string, object?> { ["type"] = type, ["role"] = part.Role ?? "reference_" + family,
                        [type] = new { url = "asset://" + assetId } });
                }
                else content.Add(new Dictionary<string, object> { ["type"] = "reference_" + family, [family] = new { assetId } });
            }
            NativeMediaOptions.Set(body, ark ? "content" : "parts", content);
            using var outbound = NativeHttp.Post(ark ? ArkPath : NativePath, body, NativeHttp.Bearer(key), headers, Json, "application/json");
            ct.ThrowIfCancellationRequested();
            mayHaveStarted = true; // A lost response must not trigger a retry or delete inputs that may still be in use.
            using var response = await api.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, ct);
            string? id;
            if (response.IsSuccessStatusCode)
                id = ReadId(Property(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), "id"));
            else
            {
                JsonElement error = default;
                try
                {
                    await response.Content.LoadIntoBufferAsync(64 * 1024, ct);
                    error = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
                }
                catch (Exception e) when (e is HttpRequestException or JsonException or NotSupportedException) { }
                var details = Property(error, "details");
                if (details.ValueKind != JsonValueKind.Object) details = Property(Property(error, "error"), "details");
                id = ReadId(Property(details, "generation_id"));
                if (id is null)
                {
                    mayHaveStarted = (int)response.StatusCode is not (400 or 401 or 403 or 404 or 413 or 415 or 422 or 429);
                    throw new ProviderRequestException(ErrorMessage(error, key, "Sand AI rejected video creation."),
                        (int)response.StatusCode is >= 400 and < 500 ? (int)response.StatusCode : 502);
                }
            }
            if (id is null) throw new JsonException("Sand AI did not return a valid generation ID.");

            return new()
            {
                Operation = JsonSerializer.Serialize(new Job(id, request.Model, ark, [.. owned]), Json),
                Warnings = request.N is > 1 ? [new { type = "unsupported", feature = "n" }] : [],
                ProviderMetadata = NativeMediaOptions.Metadata(Id, new { id }),
                Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
            };
        }
        catch
        {
            if (!mayHaveStarted) await CleanAsync(api, owned, key);
            throw;
        }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<Job>(operation, Json);
        if (job is null || !ValidDecimalId(job.Id) || string.IsNullOrWhiteSpace(job.Model) || job.Assets is null
            || job.Assets.Length > 20 || job.Assets.Any(asset => !ValidDecimalId(asset)))
            throw new ProviderRequestException("Invalid Sand AI operation.");
        var key = RequiredKey(credentials, Id);
        using var api = clients.CreateClient(Id);
        using var response = await SendAsync(api, HttpMethod.Get, $"{(job.Ark ? ArkPath : NativePath)}/{job.Id}", null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (ReadId(Property(raw, "id")) != job.Id) throw new JsonException("Sand AI returned a different generation ID.");
        var status = String(raw, "status");
        var output = Property(raw, job.Ark ? "content" : "output");
        var url = String(output, job.Ark ? "video_url" : "videoUrl");
        VideoOperationStatusResult result;
        var cleaned = true;
        if (status is "queued" or "processing" or "running") result = new VideoOperationPendingResult();
        else if (status is "succeeded" or "failed" or "canceled" or "cancelled" or "expired")
        {
            try
            {
                if (status != "succeeded" || string.IsNullOrWhiteSpace(url))
                    result = new VideoOperationErrorResult { Error = status == "succeeded" ? "Sand AI returned no playable video."
                        : ErrorMessage(raw, key, $"Sand AI video generation {status}.") };
                else
                {
                    using var delivery = clients.CreateClient(DeliveryClient);
                    try { result = await DownloadAsync(delivery, url, "mp4", ct); }
                    catch (Exception e) when (e is HttpRequestException or IOException)
                    { throw new ProviderRequestException("Could not download the Sand AI video. Poll the operation again to retry delivery.", 502); }
                }
            }
            finally { cleaned = await CleanAsync(api, job.Assets, key); }
        }
        else throw new JsonException("Unexpected Sand AI video status.");
        var safe = Copy(raw)!.AsObject();
        safe.Remove("error");
        if (safe[job.Ark ? "content" : "output"] is System.Text.Json.Nodes.JsonObject delivered)
        {
            delivered.Remove("videoUrl");
            delivered.Remove("video_url");
            delivered.Remove("urlExpiresAt");
        }
        if (String(Property(raw, "error"), "code") is { } code && ProviderErrorText.Sanitize(code, [key]) is { } safeCode)
            safe["error"] = new System.Text.Json.Nodes.JsonObject { ["code"] = safeCode };
        if (!cleaned) safe["assetCleanupPending"] = true;
        result.ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(safe, Json), key));
        result.Response = new() { ModelId = job.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        return result;
    }

    private async Task<bool> CleanAsync(HttpClient client, IEnumerable<string> ids, string key)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clean = true;
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            try
            {
                using var delete = new HttpRequestMessage(HttpMethod.Delete, $"{AssetsPath}/{id}");
                delete.Headers.Authorization = new("Bearer", key);
                using var response = await client.SendAsync(delete, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound) continue;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException) { }
            clean = false;
        }
        if (!clean) log.LogWarning("One or more temporary Sand AI assets could not be deleted.");
        return clean;
    }

    private static string ErrorMessage(JsonElement raw, string key, string fallback)
    {
        var message = String(Property(raw, "error"), "message") ?? String(raw, "message");
        return message is not null && !message.Contains("://", StringComparison.Ordinal) && !message.Contains("data:", StringComparison.OrdinalIgnoreCase)
            ? ProviderErrorText.Sanitize(message, [key]) ?? fallback : fallback;
    }

    private static string? ReadId(JsonElement value)
    {
        var id = value.ValueKind switch { JsonValueKind.Number => value.GetRawText(), JsonValueKind.String => value.GetString(), _ => null };
        return ValidDecimalId(id) ? id : null;
    }

    private static bool ValidDecimalId(string? id) => id is { Length: > 0 and <= 19 } && id[0] != '0'
        && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0;
}
