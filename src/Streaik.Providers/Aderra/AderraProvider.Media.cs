using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Aderra;

internal sealed partial class AderraProvider : IImageProvider, INativeAudioSpeechProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider, IVideoProvider
{
    private static readonly string[] SpeechModels = ["aderra-voice-1", "aderra-voice-2"];
    private static readonly string[] SpeechHeaders = ["x-aderra-chunks", "x-aderra-billed-micro", "x-aderra-characters"];
    private static readonly HashSet<string> ImageFields = new(StringComparer.Ordinal) { "model", "prompt", "size", "maxPriceMicro", "images" };
    private static readonly HashSet<string> VideoReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt", "output" };
    private static readonly string[] MusicModels = ["aderra-music", "aderra-music-wild", "lyria-3.5", "lyria-3-pro", "ace-step-1.5",
        .. new[] { "extend-song", "upload-extend", "upload-cover", "cover", "mashup", "add-vocals", "add-instrumental", "replace-section",
            "separate-vocals", "split-stems", "lyrics", "timestamped-lyrics", "boost-style", "persona", "voice-validate", "voice-create", "voice-check",
            "speech", "speech-script", "sounds", "wav", "video", "recovery", "midi" }.Select(task => $"aderra-music-{task}")];

    public bool IsSpeechModel(string model) => SpeechModels.Contains(model.Split('/', 2)[0], StringComparer.Ordinal);
    public bool IsTranscriptionModel(string model) => false;
    internal static bool IsMusicModel(string model) => MusicModels.Contains(model, StringComparer.Ordinal);

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync("images/generations", request, request.ResponseFormat, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("Aderra does not support image masks.", 422);
        var pictures = (request.Images ?? []).Select(image => image.ImageUrl
            ?? throw new ProviderRequestException("Image edits require a URL or inline data, not a file ID.", 422)).ToList();
        foreach (var file in request.ImageFiles ?? [])
        {
            if (file.Length > 6 * 1024 * 1024) throw new ProviderRequestException("Aderra image is too large.", 413);
            using var stream = file.OpenReadStream();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            pictures.Add($"data:{file.ContentType};base64,{Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length)}");
        }
        return await ImageAsync("images/edits", request, null, headers, ct, pictures);
    }

    private async Task<OpenAIImagesResponse> ImageAsync<T>(string path, T request, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct, List<string>? pictures = null)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        if (format is null && body.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } responseFormat)
            format = responseFormat.GetString();
        if (body.GetValueOrDefault("n").ValueKind == JsonValueKind.Number && body["n"].GetInt32() > 1)
            throw new ProviderRequestException("Aderra returns one image per request.", 422);
        if (pictures is { Count: > 0 }) NativeMediaOptions.Set(body, "images", pictures);
        if (pictures is not null && (body.GetValueOrDefault("images") is not { ValueKind: JsonValueKind.Array } images || images.GetArrayLength() == 0))
            throw new ProviderRequestException("Supply at least one explicit image for a stateless Aderra edit.", 422);
        foreach (var key in body.Keys.Where(key => !ImageFields.Contains(key)).ToArray()) body.Remove(key);
        if (pictures is null) body.Remove("images");

        var raw = await PostMediaAsync(path, body, headers, TimeSpan.FromMinutes(10), ct);
        var result = raw.Deserialize<OpenAIImagesResponse>(Json) ?? throw new JsonException("Missing Aderra image response.");
        if (result.Data is not [{ } image]) throw new JsonException("Expected one Aderra image result.");
        var metadata = NativeMediaOptions.ReadFlat(Id, result.AdditionalProperties, new HashSet<string> { "data" });
#pragma warning disable CS0618 // Aderra sometimes returns an HTTPS URL rather than bytes.
        if (image.Url is { Length: > 0 } url)
        {
            PublicMediaDelivery.RequirePublicHttpsUri(url);
            NativeMediaOptions.Set(metadata, "url", url);
            if (format != "url")
            {
                using var delivery = CreateClient(Assets);
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "image/png", 20 * 1024 * 1024, ct);
                if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Aderra returned a non-image result.");
                result.OutputFormat = mime[6..];
                image.B64Json = data;
                image.Url = null;
            }
        }
        else if (image.B64Json is { Length: > 0 }) result.OutputFormat = "png";
        else throw new JsonException("Missing Aderra image data.");
#pragma warning restore CS0618
        (result.AdditionalProperties ??= new())["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, metadata), Json);
        return result;
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = request.Deserialize<AudioSpeechRequest>(Json) ?? throw new ProviderRequestException("Missing speech request.");
        options.Model = model;
        return SpeakAsync(options, headers, ct);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        body.Remove("stream_format");
        body.Remove("stream");
        if (request.Model.Split('/', 2) is [var model, { Length: > 0 } selectedVoice])
        {
            NativeMediaOptions.Set(body, "model", model);
            NativeMediaOptions.Set(body, "voice", selectedVoice);
        }
        if (!body.ContainsKey("voice")) NativeMediaOptions.Set(body, "voice", "Kore");
        using var client = CreateClient();
        using var message = NativeHttp.Post("audio/speech", body, ChatAuth(), headers, Json, "audio/*");
        using var upstream = await NativeHttp.SendAsync(client, message, ct, MediaError);
        var responseHeaders = SafeHeaders(upstream, SpeechHeaders);
        var audio = upstream.Content;
        upstream.Content = null;
        var result = new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new { headers = responseHeaders })) { ResponseHeaders = responseHeaders };
        foreach (var (name, value) in responseHeaders) result.Headers.TryAddWithoutValidation(name, value);
        return result;
    }

    private static Dictionary<string, string> SafeHeaders(HttpResponseMessage response, string[] extra)
    {
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var name in extra)
            if (response.Headers.TryGetValues(name, out var values)) headers[name] = string.Join(", ", values);
        return headers;
    }

    private async Task<JsonElement> PostMediaAsync(string path, object payload, IReadOnlyDictionary<string, string> headers, TimeSpan timeout, CancellationToken ct)
    {
        using var client = CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var message = NativeHttp.Post(path, payload, ChatAuth(), headers, Json, "application/json");
        using var result = await NativeHttp.SendAsync(client, message, deadline.Token, MediaError);
        return await NativeHttp.ReadAsync<JsonElement>(result, Json, deadline.Token);
    }

    private static string? MediaError(JsonElement value) => String(value, "message") ?? String(value, "error");

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.N is > 1 || request.Fps is not null) throw new ProviderRequestException("Aderra does not support multiple videos or a custom frame rate.", 422);
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, VideoReserved);
        NativeMediaOptions.Set(body, "model", request.Model);
        if (!string.IsNullOrWhiteSpace(request.Prompt)) NativeMediaOptions.Set(body, "prompt", request.Prompt);
        if (request.Duration is { } duration)
        {
            if (duration <= 0 || duration > int.MaxValue || duration != Math.Truncate(duration)) throw new ProviderRequestException("Duration must be a positive whole number.");
            NativeMediaOptions.Set(body, "duration", (int)duration);
        }
        if (request.Seed is { } seed) NativeMediaOptions.Set(body, "seed", seed);
        if (request.Resolution is { } resolution) NativeMediaOptions.Set(body, "resolution", resolution);
        if (request.AspectRatio is { } ratio) NativeMediaOptions.Set(body, "aspect_ratio", ratio);
        if (request.GenerateAudio is { } sound) NativeMediaOptions.Set(body, "sound", sound);

        var first = request.FrameImages?.FirstOrDefault(frame => frame.FrameType == "first_frame")?.Image ?? request.Image;
        var last = request.FrameImages?.FirstOrDefault(frame => frame.FrameType == "last_frame")?.Image;
        var inputs = request.InputReferences?.ToArray() ?? [];
        var mode = body.TryGetValue("mode", out var configured) && configured.ValueKind == JsonValueKind.String ? configured.GetString() :
            inputs.Length != 0 ? "reference" : first is not null || body.ContainsKey("image") ? "image" : "text";
        NativeMediaOptions.Set(body, "mode", mode);
        if (last is not null)
        {
            NativeMediaOptions.Set(body, "end_frame", true);
            NativeMediaOptions.Set(body, "end_frame_image", Inline(last, "image/"));
        }

        var pictures = (first is null ? inputs : inputs.Prepend(first)).Where(IsImage).ToArray();
        var videos = inputs.Where(f => HasType(f, "video/")).ToArray();
        var audio = inputs.Where(f => HasType(f, "audio/")).ToArray();
        if (inputs.Any(f => !IsImage(f) && !HasType(f, "audio/") && !HasType(f, "video/")))
            throw new ProviderRequestException("Unsupported Aderra video attachment.", 422);

        if (mode == "reference")
        {
            if (pictures.Length != 0) NativeMediaOptions.Set(body, "reference_images", pictures.Select(f => Inline(f, "image/")).ToArray());
            if (audio.Length != 0) NativeMediaOptions.Set(body, "reference_audios", audio.Select(f => Inline(f, "audio/")).ToArray());
            if (videos.Length != 0 && body.ContainsKey("reference_video_refs")) throw new ProviderRequestException("Send video attachments or reference_video_refs, not both.");
            if (videos.Length != 0)
            {
                var ids = new List<string>();
                foreach (var file in videos) ids.Add(await UploadVideoAsync(file, headers, ct));
                NativeMediaOptions.Set(body, "reference_video_refs", ids);
            }
            if (!body.ContainsKey("reference_images") && !body.ContainsKey("reference_video_refs") && !body.ContainsKey("image_count") && !body.ContainsKey("reference_video_count"))
                throw new ProviderRequestException("Supply explicit Aderra reference images or videos.", 422);
            body.TryAdd("image_count", JsonSerializer.SerializeToElement(0));
        }
        else
        {
            if (mode == "swap" && pictures.Length > 1) NativeMediaOptions.Set(body, "images", pictures.Select(f => Inline(f, "image/")).ToArray());
            else if (pictures is [var picture]) NativeMediaOptions.Set(body, "image", Inline(picture, "image/"));
            else if (pictures.Length > 1) throw new ProviderRequestException("This Aderra video mode accepts one image.", 422);
            if (videos.Length > 1 || videos.Length == 1 && (mode is "text" or "image" or "lipsync" || body.ContainsKey("source_video_ref")))
                throw new ProviderRequestException("This Aderra video mode does not accept additional video attachments.", 422);
            if (videos is [var source]) NativeMediaOptions.Set(body, "source_video_ref", await UploadVideoAsync(source, headers, ct));
            if (audio.Length != 0)
            {
                if (mode != "lipsync" || audio is not [var voice]) throw new ProviderRequestException("Only lipsync accepts an audio attachment in this mode.", 422);
                NativeMediaOptions.Set(body, "audio", Inline(voice, "audio/"));
            }
            if (mode is "image" or "motion" or "lipsync" or "swap" && !body.ContainsKey("image") && !body.ContainsKey("images"))
                throw new ProviderRequestException("Supply an explicit image for this Aderra video mode.", 422);
            if (mode is "edit" or "extend" or "swap" or "motion" or "upscale" && !body.ContainsKey("source_video_ref") && !body.ContainsKey("source_video"))
                throw new ProviderRequestException("Supply a source video or an explicit Aderra source reference.", 422);
            if (mode == "lipsync" && !body.ContainsKey("audio") && !body.ContainsKey("audio_source"))
                throw new ProviderRequestException("Supply explicit audio for Aderra lipsync.", 422);
        }
        var raw = await PostMediaAsync("videos/generations", body, headers, TimeSpan.FromMinutes(51), ct);
        if (Array(Property(raw, "data")).ToArray() is not [var item] || String(item, "url") is not { Length: > 0 } url)
            throw new JsonException("Missing Aderra video result.");
        PublicMediaDelivery.RequirePublicHttpsUri(url);
        return new VideoOperationStartResult
        {
            Operation = JsonSerializer.Serialize(new CompletedVideo(request.Model, raw), Json),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Response = VideoResponseInfo(request.Model)
        };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        _ = ApiKey();
        var result = JsonSerializer.Deserialize<CompletedVideo>(operation, Json) ?? throw new ProviderRequestException("Invalid Aderra video operation.");
        var item = Array(Property(result.Raw, "data")).Single();
        var url = String(item, "url") ?? throw new JsonException("Missing Aderra video URL.");
        using var delivery = CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "video/mp4", 64 * 1024 * 1024, ct);
        if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Aderra returned a non-video result.");
        return new VideoOperationCompletedResult
        {
            Videos = [new() { Data = data, MediaType = mime }], Response = VideoResponseInfo(result.Model),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, result.Raw)
        };
    }

    private HeaderResponseData VideoResponseInfo(string model) => new() { ModelId = model, Timestamp = DateTime.UtcNow };
    private sealed record CompletedVideo(string Model, JsonElement Raw);

    private async Task<string> UploadVideoAsync(VideoFile file, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        // URL inputs are provider-issued references, never fetched by the gateway or uploaded again.
        if (file is VideoFileUrl { Url: { Length: > 0 } url }) return url;
        var inline = Inline(file, "video/");
        var comma = inline.IndexOf(',');
        var mime = inline[5..(comma - 7)];
        var bytes = Convert.FromBase64String(inline[(comma + 1)..]);
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "videos/uploads") { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        ChatAuth()(request.Headers);
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct, MediaError);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return String(raw, "id") ?? throw new JsonException("Aderra upload did not return an ID.");
    }

    private static bool IsImage(VideoFile file) => HasType(file, "image/");
    private static bool HasType(VideoFile file, string prefix) => file.MediaType?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true;

    private static string Inline(VideoFile file, string prefix)
    {
        if (file.Data is not { Length: > 0 } data || !HasType(file, prefix)) throw new ProviderRequestException("Supply the Aderra attachment as inline data.", 422);
        var uri = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? data : $"data:{file.MediaType};base64,{data}";
        var comma = uri.IndexOf(',');
        if (!uri.StartsWith($"data:{prefix}", StringComparison.OrdinalIgnoreCase) || comma < 13 || !uri[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
            || !System.Buffers.Text.Base64.IsValid(uri.AsSpan(comma + 1), out var length) || length == 0)
            throw new ProviderRequestException("Invalid Aderra attachment data.", 422);
        return uri;
    }

    internal async Task<(JsonElement Raw, List<object> Content)> GenerateMusicAsync(string model, string? prompt, string? image,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeMediaOptions.ReadScoped(Id, options, VideoReserved);
        NativeMediaOptions.Set(body, "model", model);
        if (!string.IsNullOrWhiteSpace(prompt)) NativeMediaOptions.Set(body, "prompt", prompt);
        if (image is not null) NativeMediaOptions.Set(body, "image", image);
        var raw = await PostMediaAsync("audio/music", body, headers, TimeSpan.FromMinutes(15), ct);
        var entries = Array(Property(raw, "data")).ToArray();
        var files = Array(Property(raw, "files")).ToArray();
        var content = new List<object>();
        foreach (var entry in entries)
            if (Property(entry, "text") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } text)
                content.Add(new { type = "text", text = text.ValueKind == JsonValueKind.String ? text.GetString() : text.GetRawText() });

        using var delivery = CreateClient(Assets);
        foreach (var file in files.Length != 0 ? files : entries)
        {
            if (String(file, "url") is not { Length: > 0 } url) continue;
            var fallback = String(file, "content_type") ?? (model == "aderra-music-video" ? "video/mp4" : model == "aderra-music-midi" ? "audio/midi" : "audio/mpeg");
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, 24 * 1024 * 1024, ct);
            var name = String(file, "name") ?? model;
            if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) content.Add(new { type = "audio", mimeType = mime, data });
            else content.Add(new { type = "resource", resource = new { uri = url, mimeType = mime, blob = data }, name });
        }
        if (content.Count == 0) throw new JsonException("Missing Aderra music task output.");
        return (raw, content);
    }
}
