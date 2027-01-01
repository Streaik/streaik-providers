using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class NarakeetProvider
{
    internal const string VideoModel = "markdown-video";
    private const string ScriptName = "script.md";
    private const int MaxVideoBytes = 64 * 1024 * 1024;
    private static readonly HashSet<string> BuildReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "x-api-key", "apiKey", "api_key", "authorization", "headers", "statusUrl" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!string.Equals(request.Model, VideoModel, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Unsupported Narakeet video model.", 422);
        var build = BuildOptions(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        object? upload = null;
        if (!build.ContainsKey("repository"))
        {
            if (string.IsNullOrWhiteSpace(request.Prompt))
                throw new ProviderRequestException("Narakeet video requires a Markdown script prompt or a repository and repositoryType in provider options.");
            upload = await UploadScriptAsync(client, request.Prompt, key, build, ct);
        }
        if (!build.ContainsKey("source")) build["source"] = JsonSerializer.SerializeToElement(ScriptName);
        if (!build.ContainsKey("repositoryType") || !build.ContainsKey("repository"))
            throw new ProviderRequestException("Narakeet video requires both repository and repositoryType.");

        using var message = NativeHttp.Post("video/build", build, h => h.Add(KeyHeader, key), new Dictionary<string, string>(), Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var statusUrl = PublicMediaDelivery.RequirePublicHttpsUri(String(root, "statusUrl")).AbsoluteUri;
        return new()
        {
            // The pre-signed status URL is the provider-local operation; the gateway wraps it in its protected reference.
            Operation = statusUrl,
            Warnings = VideoWarnings(request),
            ProviderMetadata = new() { [Id] = JsonSerializer.SerializeToElement(new { build = Redact(root), upload }, Json) },
            Response = VideoResponse(response, key)
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var statusUrl = PublicMediaDelivery.RequirePublicHttpsUri(operation);
        var key = RequiredKey(credentials, Id);
        using var delivery = clients.CreateClient(DeliveryClient);
        using var message = new HttpRequestMessage(HttpMethod.Get, statusUrl);
        using var response = await NativeHttp.SendAsync(delivery, message, ct);
        var status = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var metadata = new Dictionary<string, JsonElement> { [Id] = JsonSerializer.SerializeToElement(Redact(status), Json) };
        var details = VideoResponse(response, key);
        var finished = Property(status, "finished").ValueKind;
        if (finished is not (JsonValueKind.True or JsonValueKind.False))
            throw new JsonException("Narakeet video status is missing its finished flag.");
        if (finished == JsonValueKind.False) return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = details };
        if (Property(status, "succeeded").ValueKind != JsonValueKind.True)
            return new VideoOperationErrorResult { Error = String(status, "message") ?? "Narakeet video build failed.", ProviderMetadata = metadata, Response = details };

        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, String(status, "result")!, "video/mp4", MaxVideoBytes, ct);
        return new VideoOperationCompletedResult
        {
            Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
            ProviderMetadata = metadata,
            Response = details
        };
    }

    private Dictionary<string, JsonElement> BuildOptions(VideoRequest request)
    {
        var build = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (request.ProviderOptions?.TryGetValue(Id, out var native) != true) return build;
        if (native.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Narakeet provider options must be an object.");
        foreach (var field in native.EnumerateObject())
            if (!BuildReserved.Contains(field.Name)) build[field.Name] = field.Value;
        return build;
    }

    private async Task<object> UploadScriptAsync(HttpClient client, string script, string key, Dictionary<string, JsonElement> build, CancellationToken ct)
    {
        using var tokenRequest = new HttpRequestMessage(HttpMethod.Get, "video/upload-request/zip");
        tokenRequest.Headers.Add(KeyHeader, key);
        using var tokenResponse = await NativeHttp.SendAsync(client, tokenRequest, ct);
        var token = await NativeHttp.ReadAsync<JsonElement>(tokenResponse, Json, ct);
        var repository = String(token, "repository");
        var type = String(token, "repositoryType");
        var contentType = String(token, "contentType");
        if (string.IsNullOrWhiteSpace(repository) || string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(contentType))
            throw new JsonException("Narakeet returned an incomplete upload token.");

        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, true))
        {
            var entry = zip.CreateEntry(build.TryGetValue("source", out var source) && source.ValueKind == JsonValueKind.String
                ? source.GetString()! : ScriptName);
            await using var writer = entry.Open();
            await writer.WriteAsync(Encoding.UTF8.GetBytes(script), ct);
        }
        archive.Position = 0;

        // The pre-signed storage URL must not receive the API key.
        using var storage = clients.CreateClient(DeliveryClient);
        using var put = new HttpRequestMessage(HttpMethod.Put, PublicMediaDelivery.RequirePublicHttpsUri(String(token, "url"))) { Content = new StreamContent(archive) };
        put.Content.Headers.ContentType = new(contentType);
        using var uploaded = await NativeHttp.SendAsync(storage, put, ct);

        build["repository"] = JsonSerializer.SerializeToElement(repository);
        build["repositoryType"] = JsonSerializer.SerializeToElement(type);
        return new { repositoryType = type, contentType, bytes = archive.Length };
    }

    // Pre-signed continuation and download URLs are transport details, not response metadata.
    private static Dictionary<string, JsonElement> Redact(JsonElement body)
        => body.ValueKind == JsonValueKind.Object
            ? body.EnumerateObject().Where(p => p.Name is not ("statusUrl" or "result" or "poster")).ToDictionary(p => p.Name, p => p.Value)
            : [];

    private static IEnumerable<object> VideoWarnings(VideoRequest request)
    {
        if (request.N is > 1) yield return Unsupported("n");
        if (request.Duration is not null) yield return Unsupported("duration");
        if (request.Resolution is not null) yield return Unsupported("resolution");
        if (request.Fps is not null) yield return Unsupported("fps");
        if (request.Seed is not null) yield return Unsupported("seed");
        if (request.Image is not null) yield return Unsupported("image");
        if (request.InputReferences?.Any() == true) yield return Unsupported("inputReferences");
        if (request.FrameImages?.Any() == true) yield return Unsupported("frameImages");
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) yield return Unsupported("aspectRatio");
        if (request.GenerateAudio is not null) yield return Unsupported("generateAudio");

        static object Unsupported(string feature) => new { type = "unsupported", feature };
    }

    private static HeaderResponseData VideoResponse(HttpResponseMessage response, string key) => new()
    {
        ModelId = $"{Id}/{VideoModel}",
        Timestamp = DateTime.UtcNow,
        Headers = NativeHttp.SafeResponseMetadataHeaders(response.Headers.Concat(response.Content.Headers)
                .ToDictionary(pair => pair.Key, pair => (string?)string.Join(", ", pair.Value), StringComparer.OrdinalIgnoreCase))
            .Where(pair => pair.Value is not null && !pair.Value.Contains(key, StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase)
    };
}
