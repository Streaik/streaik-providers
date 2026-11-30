using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AICCProvider
{
    private const int VideoLimit = 32 * 1024 * 1024;
    private const string VideoPath = "v1/video/generations";
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase) { "model" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields);
        var body = new JsonObject();
        foreach (var (name, value) in options) body[name] = Copy(value);
        var input = ObjectField(body, "input");
        input["prompt"] ??= request.Prompt;
        var parameters = ObjectField(body, "parameters");
        if (request.Duration is { } duration) parameters["duration"] ??= JsonSerializer.SerializeToNode(duration);
        if (!string.IsNullOrWhiteSpace(request.Resolution))
        {
            var split = request.Resolution.Trim().Split(['x', 'X', ':', '*'], StringSplitOptions.TrimEntries);
            parameters["size"] ??= split.Length == 2 && split.All(value => int.TryParse(value, out _))
                ? string.Join('*', split) : request.Resolution;
        }
        body["model"] = request.Model;

        var warnings = new List<object>();
        Warn(request.Fps, "fps"); Warn(request.N is > 1 ? request.N : null, "n"); Warn(request.Seed, "seed");
        Warn(request.AspectRatio, "aspectRatio"); Warn(request.Image, "image"); Warn(request.GenerateAudio, "generateAudio");
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, VideoPath, JsonContent.Create(body, options: Json), "Bearer", ApiKey(), headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var operation = String(raw, "id");
        if (!ValidOperation(operation)) throw new JsonException("AICC did not return a valid video task ID.");
        return new() { Operation = operation!, Warnings = warnings, ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow } };

        void Warn(object? value, string feature) { if (value is not null) warnings.Add(new { type = "unsupported", feature }); }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidOperation(operation)) throw new ProviderRequestException("Invalid AICC video operation.");
        var key = ApiKey();
        using var client = CreateClient();
        using var poll = await SendAsync(client, HttpMethod.Get, $"{VideoPath}/{operation}", null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(poll, Json, ct);
        var metadata = NativeMediaOptions.Metadata(Id, raw);
        var status = String(raw, "status")?.ToLowerInvariant();
        VideoOperationStatusResult result;
        if (status is "failed" or "error" or "canceled" or "cancelled")
            result = new VideoOperationErrorResult { Error = $"AICC video task {status}." };
        else if (status is not ("succeeded" or "completed" or "success")) result = new VideoOperationPendingResult();
        else
        {
            var details = Property(raw, "metadata");
            var url = String(raw, "url") ?? String(raw, "video_url") ?? String(details, "url") ?? String(details, "video_url");
            var fallback = String(raw, "format")?.Equals("webm", StringComparison.OrdinalIgnoreCase) == true ? "video/webm" : "video/mp4";
            string data, mime;
            if (!string.IsNullOrWhiteSpace(url))
            {
                using var assets = CreateClient(Assets);
                var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
                if (uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)) fallback = "video/webm";
                (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, fallback, VideoLimit, ct);
            }
            else
            {
                using var download = await SendAsync(client, HttpMethod.Get, $"v1/videos/{operation}/content", null, "Bearer", key, headers, ct);
                var type = download.Content.Headers.ContentType?.MediaType;
                mime = type?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true ? type : fallback;
                if (type is not (null or "application/octet-stream") && !type.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("AICC returned an invalid video content type.");
                await using var stream = await download.Content.ReadAsStreamAsync(ct);
                data = await BoundedBase64Async(stream, VideoLimit, ct);
            }
            if (data.Length == 0 || !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new IOException("AICC returned no usable video.");
            result = new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }] };
        }
        result.ProviderMetadata = metadata;
        result.Response = new() { Timestamp = DateTime.UtcNow, ModelId = String(raw, "model") ?? Id };
        return result;
    }

    private static JsonObject ObjectField(JsonObject fields, string name)
    {
        if (fields[name] is JsonObject obj) return obj;
        if (fields[name] is not null) throw new ProviderRequestException($"AICC {name} must be an object.");
        var value = new JsonObject();
        fields[name] = value;
        return value;
    }

    private static bool ValidOperation(string? id) => id is { Length: > 0 and <= 200 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}
