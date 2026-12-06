using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class EverypixelLabsProviderRegistration
{
    public static IServiceCollection AddEverypixelLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EverypixelLabsProvider.Id, "https://api.everypixel.com/v1/");
        PublicMediaDelivery.AddClient(services, EverypixelLabsProvider.Assets);
        return services.AddProvider<EverypixelLabsProvider>(EverypixelLabsProvider.Id);
    }
}

internal sealed partial class EverypixelLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider
{
    internal const string Id = "everypixellabs";
    internal const string Assets = "everypixellabs-assets";
    private const int AudioLimit = 25 * 1024 * 1024;
    private const int ImageLimit = 25 * 1024 * 1024;
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly Uri AssetBase = new("https://api.everypixel.com/");
    private static readonly string[] UrlFields = ["url", "image_url", "video_url", "audio_url", "file_url", "file", "path", "urls", "images", "videos", "output", "download_url"];

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    private async Task<Job> SubmitAsync(string endpoint, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id).Trim();
        var token = key.Contains(':') ? Convert.ToBase64String(Encoding.UTF8.GetBytes(key)) : key;
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, endpoint, JsonContent.Create(payload, options: Json), "Basic", token, headers, ct);
        var job = await ReadJobAsync(response, ct);
        if (!ValidTaskId(job.Id)) throw new JsonException("EverypixelLabs returned no valid task ID.");
        return job;
    }

    private async Task<Job> StatusAsync(string taskId, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Get, "status?task_id=" + Uri.EscapeDataString(taskId));
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await ReadJobAsync(response, ct);
    }

    private static async Task<Job> ReadJobAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (body.ValueKind != JsonValueKind.Object) throw new JsonException("EverypixelLabs returned an invalid task response.");
        return new(String(body, "task_id"), String(body, "status"), body, NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private async Task<(Job Started, Job Final)> RunAsync(string endpoint, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            var started = await SubmitAsync(endpoint, payload, headers, deadline.Token);
            var current = started;
            if (!current.Succeeded && !current.Failed) current = await StatusAsync(started.Id!, deadline.Token);
            while (!current.Succeeded && !current.Failed)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token);
                current = await StatusAsync(started.Id!, deadline.Token);
            }
            if (current.Failed) throw new IOException("EverypixelLabs task failed.");
            return (started, current);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("EverypixelLabs task timed out.", 504);
        }
    }

    private Dictionary<string, JsonElement> TaskMetadata(string taskId, Job current, Job? started = null)
        => NativeMediaOptions.Metadata(Id, new { task_id = taskId, status = current.Status,
            create = started is null ? (JsonElement?)null : Safe(started.Body), poll = started == current ? (JsonElement?)null : Safe(current.Body) });

    private JsonElement Safe(JsonElement body)
    {
        var key = RequiredKey(credentials, Id).Trim();
        var safe = NativeMediaOptions.SafeResult(body, key);
        if (key.Contains(':')) safe = NativeMediaOptions.SafeResult(safe, Convert.ToBase64String(Encoding.UTF8.GetBytes(key)));
        foreach (var url in RawUrls(Property(body, "result")).Where(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Query.Length > 0 || uri.Fragment.Length > 0)))
            safe = NativeMediaOptions.SafeResult(safe, key, url);
        return safe;
    }

    private static IEnumerable<string> RawUrls(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String when value.GetString() is { Length: > 0 } url => [url],
        JsonValueKind.Array => Array(value).SelectMany(RawUrls),
        JsonValueKind.Object => value.EnumerateObject().Where(field => UrlFields.Contains(field.Name, StringComparer.OrdinalIgnoreCase)).SelectMany(field => RawUrls(field.Value)),
        _ => []
    };

    private static IEnumerable<Uri> OutputUrls(Job job) => RawUrls(Property(job.Body, "result"))
        .Distinct(StringComparer.Ordinal).Select(url => PublicMediaDelivery.RequirePublicHttpsUri(new Uri(AssetBase, url).AbsoluteUri));

    private static string MediaInput(string? data, string mime)
    {
        if (string.IsNullOrWhiteSpace(data)) throw new ProviderRequestException("EverypixelLabs media input is required.");
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(data, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") return data;
        return $"data:{mime};base64,{data}";
    }

    private static bool ValidTaskId(string? taskId) => taskId is { Length: > 0 and <= 256 } && !taskId.Any(char.IsControl);

    private sealed record Job(string? Id, string? Status, JsonElement Body, Dictionary<string, string> Headers)
    {
        public bool Succeeded => string.Equals(Status, "SUCCESS", StringComparison.OrdinalIgnoreCase);
        public bool Failed => Status?.ToUpperInvariant() is "FAILURE" or "REVOKED";
    }
}
