using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class StorkAIRegistration
{
    public static IServiceCollection AddStorkAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, StorkAIProvider.Id, "https://api.stork.ai/api/v1/");
        PublicMediaDelivery.AddClient(services, StorkAIProvider.Assets);
        return services.AddProvider<StorkAIProvider>(StorkAIProvider.Id, "Idempotency-Key");
    }
}

internal sealed class StorkAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IVideoProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "storkai", Assets = "storkai-assets";
    internal const string TalkingPhoto = "talking-photo", SingingVideo = "singing-video", Speech = "speech";
    private const int MaxVideoBytes = 64 * 1024 * 1024, MaxAudioBytes = 32 * 1024 * 1024;
    private static readonly HashSet<string> NoReservedFields = new(StringComparer.OrdinalIgnoreCase);

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id)) ? Enumerable.Empty<Model>() : new[]
        {
            new Model { Id = TalkingPhoto, Name = "Talking Photo", OwnedBy = "StorkAI", Type = "video", Tags = ["video"] },
            new Model { Id = SingingVideo, Name = "Singing Video", OwnedBy = "StorkAI", Type = "video", Tags = ["video"] },
            new Model { Id = Speech, Name = "Speech", OwnedBy = "StorkAI", Type = "speech" }
        }).ToAsyncEnumerable();

    public bool IsSpeechModel(string model) => model == Speech;
    public bool IsTranscriptionModel(string model) => false;
    internal static int PollSeconds(string model) => model == SingingVideo ? 60 : 10;

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model is not (TalkingPhoto or SingingVideo)) throw new ProviderRequestException("Unknown StorkAI video model.", 422);
        var body = BuildVideo(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var started = await SendAsync(client, key, request.Model, ct, body, IdempotencyKey(headers));
        var id = JobId(started.Body);
        return new()
        {
            Operation = $"{request.Model}:{id}",
            Warnings = request.Model == SingingVideo && !string.IsNullOrWhiteSpace(request.Prompt)
                ? [new { type = "unsupported", feature = "prompt" }] : [],
            ProviderMetadata = Metadata(started.Body, key), Response = started.Response
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var parts = operation.Split(':', 2);
        if (parts.Length != 2 || parts[0] is not (TalkingPhoto or SingingVideo) || string.IsNullOrWhiteSpace(parts[1]))
            throw new ProviderRequestException("Invalid StorkAI video operation.", 404);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var result = await SendAsync(client, key, $"{parts[0]}?id={Uri.EscapeDataString(parts[1])}", ct);
        if (JobId(result.Body) != parts[1]) throw new JsonException("StorkAI returned a different video job.");
        var status = String(result.Body, "status");
        var url = String(result.Body, "video_url");
        var metadata = Metadata(result.Body, key, url);
        VideoOperationStatusResult video;
        switch (status)
        {
            case "queued" or "running": video = new VideoOperationPendingResult(); break;
            case "failed": video = new VideoOperationErrorResult { Error = Failure(result.Body, key, "StorkAI video render failed.") }; break;
            case "succeeded":
                if (string.IsNullOrWhiteSpace(url)) throw new JsonException("StorkAI completed the render without a video URL.");
                var (data, _) = await DownloadAsync(url, "video/mp4", MaxVideoBytes, ct);
                video = new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = "video/mp4" }] };
                break;
            default: throw new JsonException("StorkAI returned an unknown video status.");
        }
        video.ProviderMetadata = metadata;
        video.Response = result.Response;
        return video;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown StorkAI speech model.", 422);
        if (request.ResponseFormat is { Length: > 0 } format && !format.Equals("mp3", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("StorkAI Speech only returns MP3.", 422);
        if (request.StreamFormat is not (null or "audio")) throw new ProviderRequestException("StorkAI Speech returns completed audio, not SSE.", 422);
        if (request.Speed is not (null or 1) || !string.IsNullOrWhiteSpace(request.Instructions))
            throw new ProviderRequestException("StorkAI Speech does not accept speed changes or instructions.", 422);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, NoReservedFields);
        var text = NeedText(Combine(request.Input, Option(options, "text"), "text"), 20_000);
        var voice = Combine(request.Voice, Option(options, "voice_id"), "voice_id")
            ?? throw new ProviderRequestException("StorkAI Speech requires a voice (voice_id).", 422);
        var body = Common(options, paid: true);
        body["text"] = text;
        body["voice_id"] = voice;
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromMinutes(30));
        var result = await SendAsync(client, key, Speech, wait.Token, body, IdempotencyKey(headers));
        var id = JobId(result.Body);
        try
        {
            while (String(result.Body, "status") is "queued" or "running")
            {
                await Task.Delay(TimeSpan.FromSeconds(5), wait.Token);
                result = await SendAsync(client, key, $"{Speech}?id={Uri.EscapeDataString(id)}", wait.Token);
                if (JobId(result.Body) != id) throw new JsonException("StorkAI returned a different speech job.");
            }
            if (String(result.Body, "status") is "failed" or "stopped")
                throw new ProviderRequestException(Failure(result.Body, key, "StorkAI speech generation failed or stopped."), 502);
            if (String(result.Body, "status") != "done" || String(result.Body, "audio_url") is not { Length: > 0 } url)
                throw new JsonException("StorkAI did not return a completed MP3.");
            var (data, _) = await DownloadAsync(url, "audio/mpeg", MaxAudioBytes, wait.Token);
            return new SpeechProviderResponse(new ByteArrayContent(Convert.FromBase64String(data))
                { Headers = { ContentType = new MediaTypeHeaderValue("audio/mpeg") } }, Metadata(result.Body, key, url));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && wait.IsCancellationRequested)
        {
            throw new ProviderRequestException("StorkAI Speech did not finish in time. Check the existing job in StorkAI before retrying.", 504);
        }
    }

    private static Dictionary<string, object> BuildVideo(VideoRequest request)
    {
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, NoReservedFields);
        var singing = request.Model == SingingVideo;
        var body = Common(options, paid: !singing);
        if (request.FrameImages?.Any() == true || request.N is not (null or 1) || request.Fps is not null
            || request.Seed is not null || request.GenerateAudio == false)
            throw new ProviderRequestException("StorkAI video produces one clip with audio and does not accept frame images, fps, or seed.", 422);

        var image = Option(options, "image_url");
        var audio = Option(options, "audio_url");
        if (request.Image is { } photo) Add(ref image, photo, "image_url");
        foreach (var file in request.InputReferences ?? [])
        {
            if (file.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true) Add(ref image, file, "image_url");
            else if (file.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true) Add(ref audio, file, "audio_url");
            else throw new ProviderRequestException("StorkAI video accepts only image and audio references; set their media types or use image_url and audio_url.", 422);
        }
        body["image_url"] = PublicUrl(image, "image_url");
        if (audio is not null) body["audio_url"] = PublicUrl(audio, "audio_url");

        if (singing)
        {
            if (audio is null) throw new ProviderRequestException("StorkAI Singing Video requires audio_url (a public HTTPS song of at least 15 seconds).", 422);
            if (options.Keys.Any(k => k is "text" or "voice_id" or "quality" or "resolution" or "aspect_ratio") || request.Resolution is not null || request.AspectRatio is not null)
                throw new ProviderRequestException("StorkAI Singing Video does not accept text, voice, quality, resolution, or aspect ratio options.", 422);
            double? seconds = request.Duration;
            if (options.TryGetValue("seconds", out var length) && length.ValueKind != JsonValueKind.Null)
            {
                if (length.ValueKind != JsonValueKind.Number || !length.TryGetDouble(out var native) || seconds is not null && seconds != native)
                    throw new ProviderRequestException("Provide a single numeric StorkAI Singing Video duration.", 422);
                seconds = native;
            }
            if (seconds is { } duration)
            {
                if (!double.IsFinite(duration) || duration is < 15 or > 330)
                    throw new ProviderRequestException("StorkAI Singing Video duration must be between 15 and 330 seconds.", 422);
                body["seconds"] = duration;
            }
            return body;
        }

        if (request.Duration is not null || options.ContainsKey("seconds"))
            throw new ProviderRequestException("Talking Photo duration is determined by the text or audio.", 422);
        var text = Combine(request.Prompt, Option(options, "text"), "text");
        var voice = Option(options, "voice_id");
        if (audio is not null && (text is not null || voice is not null))
            throw new ProviderRequestException("StorkAI Talking Photo accepts either audio_url or text with voice_id, not both.", 422);
        if (audio is null)
        {
            if (text is null) throw new ProviderRequestException("StorkAI Talking Photo requires audio_url or text with voice_id.", 422);
            body["text"] = NeedText(text, 5_000);
            body["voice_id"] = voice ?? throw new ProviderRequestException("StorkAI Talking Photo requires voice_id when using text.", 422);
        }
        Choice(body, "quality", Option(options, "quality"), ["standard", "pro"]);
        Choice(body, "aspect_ratio", Combine(request.AspectRatio, Option(options, "aspect_ratio"), "aspect_ratio"), ["original", "16:9", "9:16", "1:1"]);
        Choice(body, "resolution", Combine(request.Resolution, Option(options, "resolution"), "resolution"), ["480p", "720p", "1080p"]);
        return body;

        static void Add(ref string? field, VideoFile file, string name)
        {
            if (file.MediaType?.Split(';', 2)[0].Trim().ToLowerInvariant() is { Length: > 0 } mime
                && (name == "image_url" ? mime is not ("image/jpeg" or "image/png" or "image/webp")
                    : mime is not ("audio/mpeg" or "audio/mp3" or "audio/wav" or "audio/wave" or "audio/x-wav" or "audio/mp4" or "audio/m4a" or "audio/x-m4a" or "audio/ogg" or "audio/webm")))
                throw new ProviderRequestException(name == "image_url" ? "StorkAI requires a JPG, PNG, or WebP image."
                    : "StorkAI audio must be MP3, WAV, M4A, OGG, or WebM.", 422);
            field = Combine(field, PublicUrl(file is VideoFileUrl url ? url.Url : file.Data, name), name);
        }
    }

    private static Dictionary<string, object> Common(Dictionary<string, JsonElement> options, bool paid)
    {
        var body = new Dictionary<string, object>(StringComparer.Ordinal);
        if (Option(options, "tier") is { } tier)
        {
            if (!paid || tier != "paid") throw new ProviderRequestException("Leave out tier or use paid where supported. StorkAI has no free API tier.", 422);
            body["tier"] = tier;
        }
        if (Option(options, "webhook_url") is { } webhook) body["webhook_url"] = PublicUrl(webhook, "webhook_url");
        return body;
    }

    private static string? Option(Dictionary<string, JsonElement> options, string name)
    {
        if (!options.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new ProviderRequestException($"StorkAI {name} must be a non-empty string.", 422);
        return value.GetString();
    }

    private static string? Combine(string? first, string? second, string name)
        => string.IsNullOrWhiteSpace(first) ? second : string.IsNullOrWhiteSpace(second) || first == second
            ? first : throw new ProviderRequestException($"Conflicting StorkAI {name} values. Provide it only once.", 422);

    private static string NeedText(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ProviderRequestException("StorkAI requires non-empty text.", 422);
        var count = 0;
        foreach (var _ in value.EnumerateRunes())
            if (++count > limit) throw new ProviderRequestException($"StorkAI text must be at most {limit} characters.", 422);
        return value;
    }

    private static void Choice(Dictionary<string, object> body, string field, string? value, string[] allowed)
    {
        if (value is null) return;
        if (!allowed.Contains(value, StringComparer.Ordinal))
            throw new ProviderRequestException($"StorkAI {field} must be one of: {string.Join(", ", allowed)}.", 422);
        body[field] = value;
    }

    private static string PublicUrl(string? value, string field)
    {
        try { return PublicMediaDelivery.RequirePublicHttpsUri(value).OriginalString; }
        catch (IOException) { throw new ProviderRequestException($"StorkAI requires {field} as a public HTTPS URL; inline files are not supported.", 422); }
    }

    private async Task<(string Data, string Mime)> DownloadAsync(string url, string mime, int limit, CancellationToken ct)
    {
        using var assets = clients.CreateClient(Assets);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var asset = await PublicMediaDelivery.DownloadAsync(assets, url, mime, limit, timeout.Token);
        if (asset.Mime != mime || asset.Data.Length == 0) throw new IOException("StorkAI returned an invalid media asset.");
        return asset;
    }

    private static string IdempotencyKey(IReadOnlyDictionary<string, string> headers)
    {
        var value = headers.FirstOrDefault(pair => pair.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value;
        if (string.IsNullOrEmpty(value)) return Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)) throw new ProviderRequestException("Invalid StorkAI Idempotency-Key.", 422);
        return value;
    }

    private static string JobId(JsonElement body)
        => String(body, "id") is { Length: > 0 and <= 256 } id ? id : throw new JsonException("StorkAI returned no valid job ID.");

    private static string Failure(JsonElement body, string key, string fallback)
    {
        var safe = NativeMediaOptions.SafeResult(body, key);
        var error = Property(safe, "error");
        var code = String(error, "code");
        var message = String(error, "message") ?? String(safe, "error");
        return (code, message) switch { ({ } c, { } m) => $"StorkAI ({c}): {m}", (null, { } m) => $"StorkAI: {m}", ({ } c, null) => $"StorkAI: {c}", _ => fallback };
    }

    private static Dictionary<string, JsonElement> Metadata(JsonElement body, string key, string? assetUrl = null)
        => new() { [Id] = NativeMediaOptions.SafeResult(body, key, assetUrl) };

    private static async Task<(JsonElement Body, HeaderResponseData Response)> SendAsync(HttpClient client, string key, string path,
        CancellationToken ct, object? body = null, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var fallback = $"StorkAI API returned HTTP {(int)response.StatusCode}.";
            var message = fallback;
            try { message = Failure(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key, fallback); }
            catch (Exception ex) when (ex is JsonException or HttpRequestException) { }
            throw new ProviderRequestException(message, (int)response.StatusCode);
        }
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var name in new[] { "Stork-Request-Id", "Idempotent-Replayed" })
            if (response.Headers.TryGetValues(name, out var values)) headers[name] = string.Join(", ", values);
        foreach (var name in headers.Where(pair => pair.Value.Contains(key, StringComparison.Ordinal)).Select(pair => pair.Key).ToArray())
            headers.Remove(name);
        return (result, new() { Timestamp = DateTime.UtcNow, Headers = headers });
    }
}
