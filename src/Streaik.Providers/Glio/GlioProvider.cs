using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class GlioProviderRegistration
{
    public static IServiceCollection AddGlio(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GlioProvider.Id, "https://api.glio.io/v1/");
        PublicMediaDelivery.AddClient(services, GlioProvider.Assets);
        return services.AddProvider<GlioProvider>(GlioProvider.Id);
    }
}

internal sealed partial class GlioProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "glio", Assets = "glio-assets";
    private static readonly HashSet<string> JobFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "action", "prompt", "input", "stream", "stream_format", "response_format", "partial_images", "output_format" };

    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models/", _ => { }, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(root, "models")))
        {
            if (String(row, "id") is not { Length: > 0 } model || !seen.Add(model) || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            var type = (String(row, "type") ?? "language").ToLowerInvariant();
            yield return new() { Id = model, Name = String(row, "name") ?? model, OwnedBy = String(row, "owned_by") ?? "Glio",
                Description = String(row, "description"), Type = type switch { "text" => "language", "tts" or "music" or "audio" => "speech", _ => type } };
        }
    }

    // Scoped options are native job roots. Flat compatibility fields are native params.
    private static Dictionary<string, JsonElement> Payload(string model, string action, string prompt,
        IReadOnlyDictionary<string, JsonElement>? options, bool scoped, out Dictionary<string, JsonElement> parameters)
    {
        var root = scoped ? NativeMediaOptions.ReadScoped(Id, options, JobFields) : NativeMediaOptions.Read(Id,
            options?.Where(pair => pair.Key is Id or "providerOptions" or "params").ToDictionary(), JobFields);
        parameters = scoped ? new(StringComparer.Ordinal) : NativeMediaOptions.ReadFlat(Id, options, JobFields);
        foreach (var alias in parameters.Keys.Where(name => name.Equals("params", StringComparison.OrdinalIgnoreCase)).ToArray()) parameters.Remove(alias);
        if (root.Remove("params", out var nested))
        {
            if (nested.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Glio params must be an object.");
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in nested.EnumerateObject()) values[field.Name] = field.Value;
            foreach (var (name, value) in NativeMediaOptions.ReadFlat(Id, values, JobFields)) NativeMediaOptions.Set(parameters, name, value);
        }
        NativeMediaOptions.Set(root, "model", model);
        NativeMediaOptions.Set(root, "action", action);
        NativeMediaOptions.Set(parameters, "prompt", prompt);
        return root;
    }

    private static void SetIf<T>(Dictionary<string, JsonElement> parameters, string name, T value)
    {
        if (value is not null) NativeMediaOptions.Set(parameters, name, value);
    }

    private sealed record JobReply(JsonElement Body, Dictionary<string, string> Headers);
    private sealed record JobMedia<T>(T Media, JsonElement Metadata, Dictionary<string, string> Headers);

    private async Task<JobReply> JobAsync(HttpMethod method, string path, Dictionary<string, JsonElement>? payload,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, method, path, payload is null ? null : JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
        var safeHeaders = NativeHttp.SafeResponseMetadataHeaders(response).Where(field => !field.Value.Contains(key, StringComparison.Ordinal)).ToDictionary();
        if (method == HttpMethod.Delete && (response.StatusCode == System.Net.HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0))
            return new(JsonSerializer.SerializeToElement(new { statusCode = (int)response.StatusCode }, Json), safeHeaders);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (body.ValueKind != JsonValueKind.Object) throw new JsonException("Glio did not return a job object.");
        return new(body, safeHeaders);
    }

    private async Task<JobMedia<T>> RunJobAsync<T>(Dictionary<string, JsonElement> payload, Dictionary<string, JsonElement> parameters,
        Func<IReadOnlyList<string>, CancellationToken, Task<T>> download, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        var token = deadline.Token;
        string? id = null;
        try
        {
            NativeMediaOptions.Set(payload, "params", parameters);
            var create = await JobAsync(HttpMethod.Post, "jobs", payload, key, headers, token);
            id = JobId(create.Body);
            var status = create;
            if (!Terminal(Status(status.Body)) || Status(status.Body) == "completed" && OutputUrls(status.Body).Count == 0)
                status = await JobAsync(HttpMethod.Get, JobPath(id), null, key, headers, token);
            while (!Terminal(Status(status.Body)))
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                status = await JobAsync(HttpMethod.Get, JobPath(id), null, key, headers, token);
            }
            if (Status(status.Body) != "completed") throw new IOException(JobError(status.Body, key));
            var media = await download(OutputUrls(status.Body), token);
            var delete = await DeleteAsync(id, key);
            id = null;
            ct.ThrowIfCancellationRequested();
            var metadata = JsonSerializer.SerializeToElement(new
                { create = Safe(create.Body, key), result = Safe(status.Body, key), delete, headers = create.Headers }, Json);
            return new(media, NativeMediaOptions.SafeResult(metadata, key), create.Headers);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("Glio job polling timed out.", 504);
        }
        finally
        {
            if (id is not null) await DeleteAsync(id, key);
        }
    }

    private async Task<JsonElement?> DeleteAsync(string id, string key)
    {
        // The upstream job is ours, so cleanup can finish even when the caller disconnected.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var result = await JobAsync(HttpMethod.Delete, JobPath(id), null, key, new Dictionary<string, string>(), deadline.Token);
            return result.Body.ValueKind == JsonValueKind.Undefined ? null : Safe(result.Body, key);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or IOException)
        { return null; }
    }

    private static string Status(JsonElement body) => String(body, "status")?.ToLowerInvariant() ?? "unknown";
    private static bool Terminal(string status) => status is "completed" or "failed" or "cancelled" or "canceled" or "error";
    private static bool ValidJobId(string? id) => id is { Length: > 0 and <= 200 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static string JobId(JsonElement body) => String(body, "id") is { } id && ValidJobId(id) ? id : throw new JsonException("Glio returned no valid job ID.");
    private static string JobPath(string id) => $"jobs/{id}";
    private static string JobError(JsonElement body, string key) => ProviderErrorText.Sanitize(String(Property(body, "error"), "message")
        ?? String(body, "error") ?? String(body, "message"), [key]) ?? "Glio job failed.";

    private static IReadOnlyList<string> OutputUrls(JsonElement body) => new[] { Property(body, "final_result"), Property(body, "result") }
        .SelectMany(Urls).Distinct(StringComparer.Ordinal).Take(33).ToArray();

    private static IEnumerable<string> Urls(JsonElement body)
    {
        if (body.ValueKind == JsonValueKind.String && body.GetString() is { Length: > 0 } url) yield return url;
        if (body.ValueKind == JsonValueKind.Array)
            foreach (var item in body.EnumerateArray())
                foreach (var entry in Urls(item)) yield return entry;
        if (body.ValueKind != JsonValueKind.Object) yield break;
        foreach (var field in new[] { "audio_url", "audioUrl", "video_url", "videoUrl", "image_url", "imageUrl", "url", "urls", "tracks", "audios", "videos", "images", "outputs", "files" })
            foreach (var entry in Urls(Property(body, field))) yield return entry;
    }

    private static JsonElement Safe(JsonElement body, string key) => NativeMediaOptions.SafeMediaResult(body, key, AssetReferences(body));

    private static IEnumerable<string> AssetReferences(JsonElement body) => body.ValueKind switch
    {
        JsonValueKind.String when body.GetString() is { } text && (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http") => [text],
        JsonValueKind.Array => body.EnumerateArray().SelectMany(AssetReferences),
        JsonValueKind.Object => body.EnumerateObject().SelectMany(field => AssetReferences(field.Value)),
        _ => []
    };

    private async Task<IReadOnlyList<(string Data, string Mime)>> DownloadAsync(IReadOnlyList<string> urls, string kind, int limit, CancellationToken ct)
    {
        if (urls.Count is 0 or > 32) throw new JsonException("Glio returned an invalid number of media outputs.");
        using var delivery = CreateClient(Assets);
        var result = new List<(string Data, string Mime)>();
        foreach (var url in urls)
        {
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var fallback = FallbackMime(kind, Path.GetExtension(uri.AbsolutePath).ToLowerInvariant());
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, limit, ct);
            if (!mime.StartsWith(kind + "/", StringComparison.OrdinalIgnoreCase)) throw new JsonException($"Glio did not return {kind} media.");
            result.Add((data, mime));
            limit -= data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
        }
        return result;
    }

    private static string FallbackMime(string kind, string extension) => (kind, extension) switch
    {
        ("image", ".jpg" or ".jpeg") => "image/jpeg", ("image", ".webp") => "image/webp", ("image", ".gif") => "image/gif",
        ("image", ".avif") => "image/avif", ("image", _) => "image/png",
        ("video", ".webm") => "video/webm", ("video", ".mov") => "video/quicktime", ("video", _) => "video/mp4",
        ("audio", ".wav") => "audio/wav", ("audio", ".flac") => "audio/flac", ("audio", ".aac") => "audio/aac",
        ("audio", ".m4a") => "audio/mp4", ("audio", ".ogg" or ".oga") => "audio/ogg", ("audio", ".opus") => "audio/opus",
        ("audio", ".pcm") => "audio/pcm", _ => "audio/mpeg"
    };
}
