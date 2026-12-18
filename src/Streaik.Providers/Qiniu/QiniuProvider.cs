using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Qiniu;

public static class QiniuRegistration
{
    public static IServiceCollection AddQiniu(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, QiniuProvider.Id, "https://api.qnaigc.com/v1/");
        PublicMediaDelivery.AddClient(services, QiniuProvider.Assets);
        return services.AddProvider<QiniuProvider>(QiniuProvider.Id);
    }
}

internal sealed class QiniuProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IVideoProvider
{
    internal const string Id = "qiniu", Assets = "qiniu-assets";
    private const string OperationPrefix = "qnv1_";
    private static readonly HashSet<string> VideoControls = new(NativeVideoMedia.Controls, StringComparer.OrdinalIgnoreCase)
        { "prompt", "id", "operation", "status" };

    protected override bool AcceptChatOptionEnvelopes => true;
    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidModel(request.Model) || string.IsNullOrWhiteSpace(request.Prompt))
            throw new ProviderRequestException("Qiniu video requires a model and prompt.");

        var body = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(body, "model", request.Model);
        Set(body, "prompt", request.Prompt);
        if (request.Duration is { } duration) Set(body, "seconds", duration.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(request.Resolution)) Set(body, "size", request.Resolution);
        if (request.Image is { } image) Set(body, "input_reference", ImageInput(image));
        var images = new List<object>();
        foreach (var reference in request.InputReferences ?? []) images.Add(new { image = ImageInput(reference) });
        foreach (var frame in request.FrameImages ?? [])
            images.Add(new { image = ImageInput(frame.Image), type = frame.FrameType?.Equals("last_frame", StringComparison.OrdinalIgnoreCase) == true ? "end_frame" : "first_frame" });
        if (images.Count > 0) Set(body, "image_list", images);

        var warnings = new List<object>();
        if (request.Seed is not null) warnings.Add(new { type = "unsupported", feature = "seed" });
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        if (request.N is > 1) warnings.Add(new { type = "unsupported", feature = "n" });
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) warnings.Add(new { type = "unsupported", feature = "aspectRatio" });
        if (request.GenerateAudio is not null) warnings.Add(new { type = "unsupported", feature = "generateAudio" });

        var key = ApiKey();
        using var client = CreateClient();
        using var outbound = NativeHttp.Post("videos", body, Bearer(key), headers, Json, "application/json");
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var id = String(raw, "id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("Qiniu returned no valid video ID.");
        return new()
        {
            Operation = OperationPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(id!, request.Model), Json)),
            Warnings = warnings,
            ProviderMetadata = Metadata(Id, SafeMediaResult(raw, key, VideoUrls(raw))),
            Response = VideoResponse(request.Model, upstream, raw, "created_at")
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var job = ParseOperation(operation);
        var key = ApiKey();
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Get, $"videos/{job.Id}");
        Bearer(key)(outbound.Headers);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var urls = VideoUrls(raw).ToArray();
        var metadata = Metadata(Id, SafeMediaResult(raw, key, urls));
        var response = VideoResponse(job.Model, upstream, raw, "completed_at", "updated_at", "created_at");
        var status = String(raw, "status")?.Trim().ToLowerInvariant();
        if (status is "failed" or "cancelled" or "canceled")
            return new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(metadata[Id], key, $"Qiniu video generation {status}."),
                ProviderMetadata = metadata, Response = response };
        if (status != "completed") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (urls.Length == 0) return new VideoOperationErrorResult { Error = "Qiniu completed without a video URL.", ProviderMetadata = metadata, Response = response };

        using var assets = CreateClient(Assets);
        var videos = new List<VideoOperationVideoData>();
        foreach (var url in urls)
        {
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
            {
                ".mov" => "video/quicktime", ".webm" => "video/webm", ".mkv" => "video/x-matroska", _ => "video/mp4"
            };
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, fallback, NativeVideoMedia.InlineLimit, ct);
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = metadata, Response = response };
    }

    private static IEnumerable<string> VideoUrls(JsonElement raw)
        => Array(Property(Property(raw, "task_result"), "videos"))
            .Select(video => String(video, "url")).OfType<string>().Where(url => !string.IsNullOrWhiteSpace(url));

    private static string ImageInput(VideoFile image)
    {
        var input = NativeVideoMedia.Input(image, "image", allowInline: true);
        // Qiniu accepts plain base64 in image fields, not a data URL wrapper.
        return input.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && input.IndexOf(',') is > 0 and var comma
            ? input[(comma + 1)..] : input;
    }

    private static HeaderResponseData VideoResponse(string model, HttpResponseMessage response, JsonElement raw, params string[] timestamps)
    {
        foreach (var field in timestamps)
            if (Property(raw, field) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var unix) && unix is >= 0 and <= 253402300799L)
                return new() { ModelId = model, Timestamp = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        return new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
    }

    private static bool ValidModel(string? model)
        => model is { Length: > 0 and <= 512 } && !string.IsNullOrWhiteSpace(model) && !model.Any(char.IsControl);

    private static VideoJob ParseOperation(string operation)
    {
        if (operation is { Length: <= 8192 } && operation.StartsWith(OperationPrefix, StringComparison.Ordinal))
        {
            try
            {
                if (JsonSerializer.Deserialize<VideoJob>(Base64Url.DecodeFromChars(operation.AsSpan(OperationPrefix.Length)), Json) is { } job
                    && NativeVideoMedia.ValidId(job.Id) && ValidModel(job.Model)) return job;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        }
        throw new ProviderRequestException("Invalid Qiniu video operation.");
    }

    private sealed record VideoJob(string Id, string Model);
}
