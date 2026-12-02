using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AIgatewayProvider : IVideoProvider
{
    private const string OperationPrefix = "aigv1_";
    private const int VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> VideoFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "duration", "resolution", "aspect_ratio", "aspectRatio", "seed", "n" };

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("AIgateway video requires a prompt.");
        var payload = ToObject(NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoFields));
        payload["model"] = request.Model;
        payload["prompt"] = request.Prompt;
        if (request.Duration is { } duration) payload["duration"] = duration;
        if (request.Resolution is { } resolution) payload["resolution"] = resolution;
        if (request.AspectRatio is { } aspectRatio) payload["aspect_ratio"] = aspectRatio;
        if (request.Seed is { } seed) payload["seed"] = seed;
        if (request.N is { } count) payload["n"] = count;

        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, "videos/generations", JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var id = String(body, "id");
        if (!ValidJobId(id)) throw new JsonException("AIgateway did not return a valid video job ID.");
        var job = new VideoJob(id!, request.Model);
        var warnings = new List<object>();
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.Image is not null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true)
            warnings.Add(new { type = "unsupported", feature = "image inputs" });
        if (request.GenerateAudio is not null) warnings.Add(new { type = "unsupported", feature = "generateAudio" });
        return new()
        {
            Operation = OperationPrefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(job, Json)),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, CleanMedia(body, key)), Warnings = warnings,
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = job.Model, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = DecodeOperation(operation);
        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Get, $"jobs/{Uri.EscapeDataString(job.Id)}", null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var state = String(body, "status")?.ToLowerInvariant() ?? throw new JsonException("AIgateway video status is missing.");
        var url = String(Property(body, "result"), "file_url");
        var metadata = NativeMediaOptions.Metadata(Id, CleanMedia(body, key, url is null ? [] : [url]));
        var response = new HeaderResponseData { Timestamp = DateTime.UtcNow, ModelId = job.Model, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        if (state is "failed" or "error" or "cancelled" or "canceled" or "expired")
        {
            var message = String(Property(body, "error"), "message") ?? String(body, "error") ?? String(body, "message");
            return Error(ProviderErrorText.Sanitize(message, [key]) ?? $"AIgateway video job {state}.");
        }
        if (state != "completed") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (string.IsNullOrWhiteSpace(url)) return Error("AIgateway completed the video job without a file.");

        var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
        using var assets = CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url,
            uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4", VideoLimit, ct);
        return new VideoOperationCompletedResult
        {
            Videos = [new() { Type = "base64", Data = data, MediaType = mime }], ProviderMetadata = metadata, Response = response
        };

        VideoOperationErrorResult Error(string message) => new() { Error = message, ProviderMetadata = metadata, Response = response };
    }

    private static bool ValidJobId(string? id) => id is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(id)
        && id is not ("." or "..") && !id.Any(ch => char.IsControl(ch) || ch is '/' or '\\');

    private static VideoJob DecodeOperation(string operation)
    {
        if (operation.Length <= 4096 && operation.StartsWith(OperationPrefix, StringComparison.Ordinal))
        {
            try
            {
                var job = JsonSerializer.Deserialize<VideoJob>(WebEncoders.Base64UrlDecode(operation[OperationPrefix.Length..]), Json);
                if (job is not null && ValidJobId(job.Id) && !string.IsNullOrWhiteSpace(job.Model)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        }
        throw new ProviderRequestException("Invalid AIgateway video operation.");
    }

    private sealed record VideoJob(string Id, string Model);
}
