using System.Buffers.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class FreedomGPTProvider
{
    private const string VideoOperationPrefix = "fgv1_";
    private const int VideoLimit = 50 * 1024 * 1024;
    private static readonly HashSet<string> VideoControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "script", "videoId", "operation", "stream"
    };

    private sealed record VideoJob(string VideoId, string Model);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var parts = request.Model.Split('/');
        if (!IsVideoModel(request.Model) || parts.Length > 3 || parts.Any(string.IsNullOrWhiteSpace))
            throw new ProviderRequestException("Select actor-gpt, actor-gpt/{actor}, or actor-gpt/{actor}/{voice}.");
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("FreedomGPT requires a video script.");

        var key = ApiKey();
        using var client = CreateClient();
        var body = ReadScoped(Id, request.ProviderOptions, VideoControls);
        var actor = parts.Length > 1
            ? await ResolveResourceAsync(client, "actors", "actorId", parts[1], ct) : OptionId(body, "actorId");
        var voice = parts.Length > 2
            ? await ResolveResourceAsync(client, "voices", "voiceId", parts[2], ct) : OptionId(body, "voiceId");
        Set(body, "actorId", actor);
        Set(body, "voiceId", voice);
        Set(body, "script", request.Prompt);

        var warnings = new List<object>();
        if (request.Duration is not null) warnings.Add(Unsupported("duration"));
        if (request.Fps is not null) warnings.Add(Unsupported("fps"));
        if (request.N is not (null or 1)) warnings.Add(Unsupported("n"));
        if (request.Seed is not null) warnings.Add(Unsupported("seed"));
        if (request.Resolution is not null) warnings.Add(Unsupported("resolution"));
        if (request.AspectRatio is not null) warnings.Add(Unsupported("aspect_ratio"));
        if (request.Image is not null) warnings.Add(Unsupported("image"));
        if (request.InputReferences?.Any() == true) warnings.Add(Unsupported("input_references"));
        if (request.FrameImages?.Any() == true) warnings.Add(Unsupported("frame_images"));
        if (request.GenerateAudio is not null) warnings.Add(Unsupported("generate_audio"));

        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "actor-gpt/create", body, Bearer(key), headers, Json, ct);
        var videoId = String(raw, "videoId");
        if (!ValidId(videoId)) throw new JsonException("FreedomGPT returned no valid videoId.");
        var native = ToObject(raw);
        native["actorId"] ??= actor;
        native["voiceId"] ??= voice;
        return new()
        {
            Operation = VideoOperationPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoJob(videoId!, request.Model), Json)),
            ProviderMetadata = Metadata(Id, SafeResult(JsonSerializer.SerializeToElement(native, Json), key)), Warnings = warnings,
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(pair => pair.Value is not null)
                    .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) }
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        VideoJob job;
        try
        {
            if (!operation.StartsWith(VideoOperationPrefix, StringComparison.Ordinal) || operation.Length > 4096) throw new FormatException();
            job = JsonSerializer.Deserialize<VideoJob>(Base64Url.DecodeFromChars(operation.AsSpan(VideoOperationPrefix.Length)), Json) ?? throw new JsonException();
            if (!ValidId(job.VideoId) || string.IsNullOrWhiteSpace(job.Model) || !IsVideoModel(job.Model)) throw new JsonException();
        }
        catch (Exception error) when (error is FormatException or JsonException)
        {
            throw new ProviderRequestException("Invalid FreedomGPT video operation.");
        }

        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Get, $"actor-gpt/get?videoId={Uri.EscapeDataString(job.VideoId)}", null, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var native = ToObject(raw);
        native["videoId"] ??= job.VideoId;
        var url = String(raw, "videoUrl");
        var metadata = Metadata(Id, SafeResult(JsonSerializer.SerializeToElement(native, Json), key, url));
        var info = new HeaderResponseData { ModelId = job.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        var status = String(raw, "status")?.Trim().ToLowerInvariant();
        if (status is "failed" or "error" or "canceled" or "cancelled")
            return new VideoOperationErrorResult { Error = $"FreedomGPT ActorGPT video {status}.", ProviderMetadata = metadata, Response = info };
        if (string.IsNullOrWhiteSpace(url))
            return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = info };

        var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
        using var delivery = CreateClient(Assets);
        var fallback = uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4";
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, VideoLimit, ct);
        if (data.Length == 0) throw new JsonException("FreedomGPT returned an empty video.");
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
            ProviderMetadata = metadata, Response = info };
    }

    private static async Task<string> ResolveResourceAsync(HttpClient client, string collection, string field, string slug, CancellationToken ct)
    {
        var entry = (await ResourcesAsync(client, collection, field, ct))
            .FirstOrDefault(entry => entry.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
        return entry?.Id ?? throw new ProviderRequestException($"Unknown FreedomGPT {field} model slug.");
    }

    private static string OptionId(Dictionary<string, JsonElement> body, string field)
    {
        var names = body.Keys.Where(name => name.Equals(field, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (names is [var name] && body[name] is { ValueKind: JsonValueKind.String } value && value.GetString()?.Trim() is { } id && ValidId(id))
            return id;
        throw new ProviderRequestException($"FreedomGPT requires a native {field} or a model that selects it.");
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 256 } && id.All(ch => !char.IsControl(ch));
    private static object Unsupported(string feature) => new { type = "unsupported", feature };
}
