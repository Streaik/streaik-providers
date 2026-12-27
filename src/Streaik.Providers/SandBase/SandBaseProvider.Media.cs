using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SandBaseProvider : IImageProvider, IStreamingImagesProvider, ISpeechProvider, IStreamingSpeechEventsProvider, IVideoProvider
{
    private const int ImageLimit = 24 * 1024 * 1024, AudioLimit = 25 * 1024 * 1024, VideoLimit = 64 * 1024 * 1024;
    private static readonly HashSet<string> MediaControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "stream_format", "partial_images", "response_format" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(ImageBody(request.AdditionalProperties, request.Model, request.Prompt, request.Size, request.N,
            request.OutputFormat, request.Quality, request.Background), headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ImageFiles?.Any() == true || request.MaskFile is not null)
            throw new ProviderRequestException("SandBase image edits require public URLs or existing asset references, not uploads.", 422);
        var body = ImageBody(request.AdditionalProperties, request.Model, request.Prompt, request.Size, request.N, request.OutputFormat, request.Quality, request.Background);
        Put(body, "input_fidelity", request.InputFidelity);
        var urls = (request.Images ?? []).Select(image => InputMedia(image.ImageUrl)).ToArray();
        if (urls.Length > 0 && !body.ContainsKey("image") && !body.ContainsKey("images"))
            body[urls.Length == 1 ? "image" : "images"] = urls.Length == 1 ? Value(urls[0]) : Value(urls);
        if (!body.ContainsKey("image") && !body.ContainsKey("images"))
            throw new ProviderRequestException("SandBase image edits require image references.");
        if (request.Mask is not null) body.TryAdd("mask", Value(InputMedia(request.Mask.ImageUrl)));
        return ImageAsync(body, headers, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data!) yield return NativeMediaOptions.CompletedImage(result, false, image.B64Json!);
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        foreach (var image in result.Data!) yield return NativeMediaOptions.CompletedImage(result, true, image.B64Json!);
    }

    private static Dictionary<string, JsonElement> ImageBody(Dictionary<string, JsonElement>? options, string? model, string? prompt, string? size,
        int? count, string? format, string? quality, string? background)
    {
        var body = Body(model, options);
        Put(body, "prompt", prompt);
        Put(body, "size", size);
        Put(body, "n", count);
        Put(body, "output_format", format);
        Put(body, "quality", quality);
        Put(body, "background", background);
        return body;
    }

    private async Task<OpenAIImagesResponse> ImageAsync(Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var run = await CompleteRunAsync(body, headers, ct);
        var sources = Sources(run.Body, "image").ToArray();
        using var delivery = CreateClient(Assets);
        var images = new List<OpenAIImageData>();
        var remaining = ImageLimit;
        string? mime = null;
        foreach (var asset in sources)
        {
            var (data, type, size) = await OutputAsync(delivery, asset, "image", ImageMime(NativeMediaOptions.StringOption(body, "output_format")), remaining, ct);
            remaining -= size;
            mime ??= type;
            images.Add(new() { B64Json = data });
        }
        if (images.Count == 0) throw new JsonException("SandBase returned no image output.");
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = images,
            OutputFormat = mime switch { "image/png" => "png", "image/jpeg" => "jpeg", "image/webp" => "webp", _ => null },
            AdditionalProperties = NativeMediaOptions.Metadata("providerMetadata", Metadata(run.Body, sources)) };
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Body(request.Model, request.AdditionalProperties);
        Put(body, "prompt", request.Input);
        Put(body, "voice", request.Voice);
        Put(body, "output_format", request.ResponseFormat);
        Put(body, "style_instructions", request.Instructions);
        Put(body, "speed", request.Speed);
        if (string.IsNullOrWhiteSpace(NativeMediaOptions.StringOption(body, "prompt"))) throw new ProviderRequestException("SandBase speech requires text.");
        var run = await CompleteRunAsync(body, headers, ct);
        var sources = Sources(run.Body, "audio").ToArray();
        var first = sources.FirstOrDefault() ?? throw new JsonException("SandBase returned no speech audio.");
        using var delivery = CreateClient(Assets);
        var (data, mime, _) = await OutputAsync(delivery, first, "audio", AudioMime(NativeMediaOptions.StringOption(body, "output_format")), AudioLimit, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(data)) { Headers = { ContentType = new(mime) } };
        return new SpeechProviderResponse(content, Metadata(run.Body, sources)) { ResponseHeaders = run.Headers };
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEventsAsync(request, false, [], headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("SandBase speech requires ordered text parts.");
        var partOptions = NativeMediaOptions.ReadScoped(Id, request.Text[0].ProviderOptions, MediaControls);
        var effective = Value(partOptions);
        var voice = request.Text[0].Voice ?? request.Voice;
        if (request.Text.Any(part => (part.Voice ?? request.Voice) != voice || !JsonElement.DeepEquals(effective,
            Value(NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, MediaControls)))))
            throw new ProviderRequestException("SandBase speech needs one voice and configuration per run.", 422);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, MediaControls);
        foreach (var field in partOptions) options[field.Key] = field.Value;
        Put(options, "language_code", request.Language);
        var format = request.OutputFormat?.Type switch { "audio/mpeg" => "mp3", "audio/ogg" => "ogg", { } type => type.Split('/').Last(), _ => null };
        return SpeechEventsAsync(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)), Voice = voice,
            ResponseFormat = format, Instructions = request.Instructions, Speed = request.Speed, AdditionalProperties = options },
            request.IncludeRawChunks == true, request.OutputFormat?.Rate is null ? [] : [new { type = "unsupported", feature = "outputFormat.rate" }], headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEventsAsync(AudioSpeechRequest request, bool raw, List<object> warnings,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = (SpeechProviderResponse)await SpeakAsync(request, headers, ct);
        yield return new SpeechStreamStartPart { Warnings = warnings };
        if (raw && response.ProviderMetadata?.TryGetValue(Id, out var metadata) == true) yield return new SpeechRawPart { RawValue = metadata };
        yield return new SpeechAudioPart { Audio = Convert.ToBase64String(await response.Content.ReadAsByteArrayAsync(ct)),
            AudioFormat = new() { Type = response.Content.Headers.ContentType!.MediaType! } };
        yield return new SpeechFinishPart { ProviderMetadata = response.ProviderMetadata };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Body(request.Model, NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, MediaControls));
        Put(body, "prompt", request.Prompt);
        Put(body, "aspect_ratio", request.AspectRatio);
        Put(body, "resolution", request.Resolution);
        Put(body, "duration", request.Duration);
        Put(body, "seed", request.Seed);
        Put(body, "n", request.N);
        Put(body, "fps", request.Fps);
        Put(body, "generate_audio", request.GenerateAudio);
        if (request.Image is { } image && !body.ContainsKey("image") && !body.ContainsKey("image_url")) body["image"] = Value(VideoInput(image));
        if (request.InputReferences?.Any() == true && !body.ContainsKey("images") && !body.ContainsKey("videos"))
            throw new ProviderRequestException("Use native images or videos fields for SandBase reference inputs.", 422);
        if (request.FrameImages?.Any() == true && !body.ContainsKey("first_frame") && !body.ContainsKey("last_frame"))
            throw new ProviderRequestException("Use native first_frame or last_frame fields for SandBase frame inputs.", 422);
        var start = await SubmitAsync(body, headers, ct);
        var id = Segment(String(start.Body, "id"));
        return new() { Operation = JsonSerializer.Serialize(new Job(id, request.Model), Json), Warnings = [],
            ProviderMetadata = Metadata(start.Body, Sources(start.Body, "video")), Response = Response(start, request.Model) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        Job job;
        try { job = JsonSerializer.Deserialize<Job>(operation, Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new ProviderRequestException("Invalid SandBase video operation."); }
        var run = await ReadRunAsync(HttpMethod.Get, "run/" + Segment(job.Id), null, headers, ct);
        var sources = Sources(run.Body, "video").ToArray();
        var metadata = Metadata(run.Body, sources);
        var response = Response(run, job.Model);
        switch (Status(run.Body))
        {
            case "pending" or "running": return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
            case "failed" or "timeout": return new VideoOperationErrorResult { ProviderMetadata = metadata, Response = response, Error = RunError(run.Body) };
            case "completed": break;
            default: throw new JsonException("SandBase returned an invalid video run status.");
        }
        using var delivery = CreateClient(Assets);
        var remaining = VideoLimit;
        var videos = new List<VideoOperationVideoData>();
        foreach (var asset in sources)
        {
            var (data, mime, size) = await OutputAsync(delivery, asset, "video", "video/mp4", remaining, ct);
            remaining -= size;
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return videos.Count > 0 ? new VideoOperationCompletedResult { Videos = videos, ProviderMetadata = metadata, Response = response }
            : new VideoOperationErrorResult { Error = "SandBase returned no video.", ProviderMetadata = metadata, Response = response };
    }

    private sealed record Job(string Id, string Model);
    private sealed record Run(JsonElement Body, Dictionary<string, string> Headers);

    private async Task<Run> CompleteRunAsync(Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        try
        {
            var result = await SubmitAsync(body, headers, token);
            string? path = null;
            while (true)
            {
                switch (Status(result.Body))
                {
                    case "completed": return result;
                    case "failed" or "timeout": throw new ProviderRequestException(RunError(result.Body), 422);
                    case "pending" or "running": break;
                    default: throw new JsonException("SandBase returned an invalid run status.");
                }
                path ??= "run/" + Segment(String(result.Body, "id"));
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                result = await ReadRunAsync(HttpMethod.Get, path, null, headers, token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new ProviderRequestException("SandBase media run timed out.", 504); }
    }

    private Task<Run> SubmitAsync(Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        foreach (var field in body) ValidateInput(field.Value, field.Key);
        return ReadRunAsync(HttpMethod.Post, "run", body, headers, ct);
    }

    private async Task<Run> ReadRunAsync(HttpMethod method, string path, Dictionary<string, JsonElement>? payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(method, path) { Content = payload is null ? null : JsonContent.Create(payload, options: Json) };
        request.Headers.Accept.ParseAdd("application/json");
        ChatAuth()(request.Headers);
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return new(body, NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private static Dictionary<string, JsonElement> Body(string? model, IReadOnlyDictionary<string, JsonElement>? options)
    {
        if (string.IsNullOrWhiteSpace(model)) throw new ProviderRequestException("SandBase requires a model ID.");
        var body = NativeMediaOptions.Read(Id, options, MediaControls, legacyMetadata: true);
        NativeMediaOptions.Set(body, "model", model);
        return body;
    }
    private static void Put<T>(Dictionary<string, JsonElement> body, string field, T value)
    {
        if (value is not null) NativeMediaOptions.Set(body, field, value);
    }
    private static string? Status(JsonElement raw) => String(raw, "status")?.ToLowerInvariant();
    private string RunError(JsonElement raw) => ProviderErrorText.Sanitize(String(Property(raw, "error"), "message") ?? String(raw, "error"), [ApiKey()])
        ?? "SandBase reported a failed media run.";
    private Dictionary<string, JsonElement> Metadata(JsonElement raw, IEnumerable<string> sources)
        => NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(raw, ApiKey(), sources));
    private static HeaderResponseData Response(Run run, string model) => new() { Headers = run.Headers, ModelId = model, Timestamp = DateTime.UtcNow };

    private static string VideoInput(VideoFile file) => InputMedia(file is VideoFileUrl url ? url.Url : file.Data);
    private static string InputMedia(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "asset"
            && uri.UserInfo.Length == 0 && uri.Host.Length > 0 ? value!
            : throw new ProviderRequestException("SandBase media inputs require public HTTP(S) URLs or existing asset references.", 422);

    private static void ValidateInput(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.String && (value.GetString()!.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || name is "b64_json" or "base64" or "image_base64" or "audio_base64" or "video_base64"))
            throw new ProviderRequestException("SandBase does not accept inline media.", 422);
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var field in value.EnumerateObject()) ValidateInput(field.Value, field.Name);
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) ValidateInput(item, name);
    }

    private static IEnumerable<string> Sources(JsonElement root, string kind)
    {
        var outputs = Property(root, "outputs");
        foreach (var output in outputs.ValueKind == JsonValueKind.Array ? Array(outputs) : new[] { outputs })
            if (Find(output) is { Length: > 0 } asset) yield return asset;

        string? Find(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.String) return item.GetString();
            if (item.ValueKind == JsonValueKind.Object)
                foreach (var field in new[] { kind + "_url", "output_url", "url", kind, "data" })
                    if (Find(Property(item, field)) is { Length: > 0 } value) return value;
            return null;
        }
    }

    private static async Task<(string Data, string Mime, int Size)> OutputAsync(HttpClient delivery, string output, string kind,
        string fallback, int limit, CancellationToken ct)
    {
        if (limit <= 0) throw new JsonException("SandBase media exceeds the inline size limit.");
        string data, mime;
        if (output.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = output.IndexOf(',');
            if (comma is < 12 or > 96 || !output[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new JsonException("SandBase returned an invalid media data URL.");
            mime = output[5..(comma - 7)];
            data = output[(comma + 1)..];
        }
        else
        {
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(output);
            var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant().TrimStart('.');
            fallback = extension switch { "png" or "jpg" or "jpeg" or "webp" => ImageMime(extension), "wav" or "ogg" or "flac" or "mp3" => AudioMime(extension),
                "mov" => "video/quicktime", "webm" => "video/webm", _ => fallback };
            (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, output, fallback, limit, ct);
        }
        if (!mime.StartsWith(kind + "/", StringComparison.OrdinalIgnoreCase) || data.Length > (limit + 2) / 3 * 4
            || !System.Buffers.Text.Base64.IsValid(data, out var bytes) || bytes == 0 || bytes > limit)
            throw new JsonException("SandBase returned invalid or oversized media.");
        return (data, mime, bytes);
    }

    private static string ImageMime(string? format) => format switch { "jpg" or "jpeg" => "image/jpeg", "webp" => "image/webp", _ => "image/png" };
    private static string AudioMime(string? format) => format switch
    { "wav" => "audio/wav", "ogg" or "ogg_opus" or "opus" => "audio/ogg", "flac" => "audio/flac", "aac" => "audio/aac", "pcm" => "audio/pcm", _ => "audio/mpeg" };
}
