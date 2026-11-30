using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class JSON2VideoRegistration
{
    public static IServiceCollection AddJSON2Video(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, JSON2VideoProvider.Id, "https://api.json2video.com/");
        PublicMediaDelivery.AddClient(services, JSON2VideoProvider.Assets);
        return services.AddProvider<JSON2VideoProvider>(JSON2VideoProvider.Id);
    }
}

internal sealed class JSON2VideoProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider, IVideoProvider
{
    internal const string Id = "json2video";
    internal const string Assets = "json2video-assets";
    private const string Movies = "v2/movies";
    private const int MaxVideoBytes = 64 * 1024 * 1024;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "project", "api_key", "apiKey", "x-api-key", "authorization", "headers" };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!string.Equals(request.Model, Id, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Unsupported JSON2Video model.", 422);
        var payload = BuildPayload(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var upstream = MovieRequest(HttpMethod.Post, Movies, key);
        upstream.Content = JsonContent.Create(payload, options: Json);
        using var response = await NativeHttp.SendAsync(client, upstream, ct);
        var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var project = String(root, "project");
        if (string.IsNullOrWhiteSpace(project)) throw new JsonException("JSON2Video returned no project ID.");
        return new()
        {
            // The gateway wraps this provider-local project ID in its existing protected reference.
            Operation = project,
            Warnings = Warnings(request),
            ProviderMetadata = Metadata(root),
            Response = Response(response, key, Timestamp(root, "timestamp"))
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(operation)) throw new ProviderRequestException("Missing JSON2Video project ID.");
        var key = RequiredKey(credentials, Id);
        var path = $"{Movies}?project={Uri.EscapeDataString(operation)}";
        using var client = clients.CreateClient(Id);
        using var upstream = MovieRequest(HttpMethod.Get, path + "&format=simple", key);
        using var response = await NativeHttp.SendAsync(client, upstream, ct);
        var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var movie = Property(root, "movie");
        if (movie.ValueKind != JsonValueKind.Object) throw new JsonException("JSON2Video returned no movie status.");
        var status = String(movie, "status")?.Trim().ToLowerInvariant();
        var metadata = Metadata(root);
        var details = Response(response, key, Timestamp(movie, "ended_at") ?? Timestamp(movie, "created_at"));
        if (status is "error" or "timeout")
            return Failed(String(movie, "message") ?? $"JSON2Video render failed ({status}).");
        if (status != "done") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = details };
        if (String(movie, "url") is not { Length: > 0 } url || string.IsNullOrWhiteSpace(url))
            return Failed("JSON2Video finished rendering without a video URL.");

        using var assets = clients.CreateClient(Assets);
        using var download = CancellationTokenSource.CreateLinkedTokenSource(ct);
        download.CancelAfter(TimeSpan.FromMinutes(2));
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, VideoMime(url), MaxVideoBytes, download.Token);
        var cleanup = await CleanupAsync(client, path, key, ct);
        return new VideoOperationCompletedResult
        {
            Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
            ProviderMetadata = Metadata(JsonSerializer.SerializeToElement(new { status = root, cleanup }, Json)),
            Response = details
        };

        VideoOperationErrorResult Failed(string error) => new() { Error = error, ProviderMetadata = metadata, Response = details };
    }

    private static Dictionary<string, object?> BuildPayload(VideoRequest request)
    {
        var payload = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (request.ProviderOptions?.TryGetValue(Id, out var native) == true)
        {
            if (native.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("JSON2Video provider options must be an object.");
            foreach (var field in native.EnumerateObject())
                if (!Reserved.Contains(field.Name)) payload[field.Name] = field.Value;
        }
        if (!string.IsNullOrWhiteSpace(request.Resolution))
        {
            payload.Remove("resolution");
            payload["resolution"] = request.Resolution;
        }
        if (payload.ContainsKey("scenes") || payload.ContainsKey("elements") || payload.ContainsKey("template")) return payload;
        if (string.IsNullOrWhiteSpace(request.Prompt))
            throw new ProviderRequestException("JSON2Video requires a prompt or provider options containing scenes, elements, or a template.");
        payload["scenes"] = new[] { new Dictionary<string, object>
        {
            ["background-color"] = "#4392F1",
            ["elements"] = new[] { new { type = "text", text = request.Prompt, duration = request.Duration is > 0 ? request.Duration.Value : 4 } }
        } };
        return payload;
    }

    private static IEnumerable<object> Warnings(VideoRequest request)
    {
        if (request.N is > 1) yield return Unsupported("n");
        if (request.Fps is not null) yield return Unsupported("fps");
        if (request.Seed is not null) yield return Unsupported("seed");
        if (request.Image is not null) yield return Unsupported("image");
        if (request.InputReferences?.Any() == true) yield return Unsupported("inputReferences");
        if (request.FrameImages?.Any() == true) yield return Unsupported("frameImages");
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) yield return Unsupported("aspectRatio");
        if (request.GenerateAudio is not null) yield return Unsupported("generateAudio");

        static object Unsupported(string feature) => new { type = "unsupported", feature };
    }

    private static HttpRequestMessage MovieRequest(HttpMethod method, string path, string key)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("x-api-key", key);
        return request;
    }

    private static async Task<object> CleanupAsync(HttpClient client, string path, string key, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = MovieRequest(HttpMethod.Delete, path, key);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var raw = await response.Content.ReadAsStringAsync(timeout.Token);
            JsonElement? body = null;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try { body = JsonSerializer.Deserialize<JsonElement>(raw, Json); }
                catch (JsonException) { /* A non-JSON cleanup response must not fail an otherwise successful render. */ }
            }
            return new { success = response.IsSuccessStatusCode, statusCode = (int)response.StatusCode, body, raw = body is null ? raw : null };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new { success = false, error = "JSON2Video cleanup timed out." };
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            return new { success = false, error = "JSON2Video cleanup failed." };
        }
    }

    private static Dictionary<string, JsonElement> Metadata(JsonElement value) => new() { [Id] = value };

    private static HeaderResponseData Response(HttpResponseMessage response, string key, DateTime? timestamp) => new()
    {
        ModelId = $"{Id}/{Id}",
        Timestamp = timestamp ?? DateTime.UtcNow,
        Headers = NativeHttp.SafeResponseMetadataHeaders(response.Headers.Concat(response.Content.Headers)
                .ToDictionary(pair => pair.Key, pair => (string?)string.Join(", ", pair.Value), StringComparer.OrdinalIgnoreCase))
            .Where(pair => pair.Value is not null && !pair.Value.Contains(key, StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase)
    };

    private static DateTime? Timestamp(JsonElement body, string name)
        => DateTimeOffset.TryParse(String(body, name), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var value)
            ? value.UtcDateTime : null;

    private static string VideoMime(string url) => Path.GetExtension(PublicMediaDelivery.RequirePublicHttpsUri(url).AbsolutePath).ToLowerInvariant() switch
    {
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        _ => "video/mp4"
    };
}
