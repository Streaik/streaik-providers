using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;

namespace Streaik.Providers;

internal sealed partial class GlioProvider : IImageProvider, IStreamingImagesProvider, ISpeechProvider, IStreamingSpeechEventsProvider, IVideoProvider
{
    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, [], null, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var images = new List<string>();
        foreach (var upload in request.ImageFiles ?? []) images.Add(await CompatibleImageGeneration.DataImageAsync(upload, ct));
        foreach (var image in request.Images ?? []) images.Add(ImageInput(image.ImageUrl));
        if (images.Count == 0) throw new ProviderRequestException("Glio image editing requires an image.");
        var mask = request.MaskFile is { } maskFile ? await CompatibleImageGeneration.DataImageAsync(maskFile, ct)
            : request.Mask is { } reference ? ImageInput(reference.ImageUrl) : null;
        return await ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.AdditionalProperties, images, mask, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), edit: true, ct);

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, int? count,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyList<string> images, string? mask,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = Payload(model, images.Count == 0 ? "generate" : "modify", prompt, options, scoped: false, out var parameters);
        SetIf(parameters, "size", size);
        SetIf(parameters, "n", count);
        if (images.Count > 0)
        {
            NativeMediaOptions.Set(parameters, "image", images[0]);
            NativeMediaOptions.Set(parameters, "images", images);
        }
        SetIf(parameters, "mask", mask);
        var result = await RunJobAsync(payload, parameters, (urls, token) => DownloadAsync(urls, "image", 32 * 1024 * 1024, token), headers, ct);
        var mime = result.Media[0].Mime;
        var sameFormat = result.Media.All(item => item.Mime == mime);
        return new()
        {
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Size = size, OutputFormat = sameFormat ? mime[6..] : null,
            Data = result.Media.Select(item => new OpenAIImageData { B64Json = item.Data }).ToList(),
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, result.Metadata), MediaHttp.Json) }
        };
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var audio = await SpeechAsync(request, headers, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(audio.Media.Data));
        content.Headers.ContentType = new(audio.Media.Mime);
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, audio.Metadata));
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEventsAsync(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is not { Type: "text", Text: not null }))
            throw new ProviderRequestException("Glio speech requires text parts.");
        var voice = request.Text[0].Voice ?? request.Voice;
        var options = Options(request.Text[0].ProviderOptions);
        var native = JsonSerializer.SerializeToNode(options, MediaHttp.Json);
        if (request.Text.Any(part => (part.Voice ?? request.Voice) != voice ||
            !JsonNode.DeepEquals(native, JsonSerializer.SerializeToNode(Options(part.ProviderOptions), MediaHttp.Json))))
            throw new ProviderRequestException("Glio requires one voice and configuration per speech request.", 422);
        return SpeechEventsAsync(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voice, Speed = request.Speed, Instructions = request.Instructions, ResponseFormat = request.OutputFormat?.Type,
            AdditionalProperties = NativeMediaOptions.Metadata(Id, options) }, request.IncludeRawChunks == true, headers, ct);

        Dictionary<string, JsonElement> Options(Dictionary<string, JsonElement>? part)
        {
            var result = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, JobFields);
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part, JobFields)) NativeMediaOptions.Set(result, name, value);
            return result;
        }
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEventsAsync(AudioSpeechRequest request, bool raw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var audio = await SpeechAsync(request, headers, ct);
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = audio.Headers };
        if (raw) yield return new SpeechRawPart { RawValue = audio.Metadata };
        yield return new SpeechAudioPart { Audio = audio.Media.Data, AudioFormat = new() { Type = audio.Media.Mime } };
        yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, audio.Metadata) };
    }

    private Task<JobMedia<(string Data, string Mime)>> SpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Glio speech requires text.");
        var payload = Payload(request.Model, "generate", request.Input, request.AdditionalProperties, scoped: false, out var parameters);
        if (!request.Model.StartsWith("suno", StringComparison.OrdinalIgnoreCase))
        {
            SetIf(parameters, "voice", request.Voice);
            SetIf(parameters, "speed", request.Speed);
        }
        return RunJobAsync(payload, parameters,
            async (urls, token) => (await DownloadAsync(urls.Take(1).ToArray(), "audio", 32 * 1024 * 1024, token))[0], headers, ct);
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = Payload(request.Model, "generate", request.Prompt, request.ProviderOptions, scoped: true, out var parameters);
        SetIf(parameters, "resolution", request.Resolution);
        SetIf(parameters, "aspect_ratio", request.AspectRatio);
        SetIf(parameters, "duration", request.Duration);
        SetIf(parameters, "fps", request.Fps);
        SetIf(parameters, "seed", request.Seed);
        SetIf(parameters, "n", request.N);
        SetIf(parameters, "generate_audio", request.GenerateAudio);
        if (request.Image is { } image) SetIf(parameters, "image", VideoInput(image));
        if (request.InputReferences?.Select(VideoInput).ToArray() is { Length: > 0 } references) SetIf(parameters, "input_references", references);
        if (request.FrameImages?.Select(frame => new { frame_type = frame.FrameType, image = VideoInput(frame.Image) }).ToArray() is { Length: > 0 } frames)
            SetIf(parameters, "frame_images", frames);
        NativeMediaOptions.Set(payload, "params", parameters);
        var key = ApiKey();
        var response = await JobAsync(HttpMethod.Post, "jobs", payload, key, headers, ct);
        return new() { Operation = JobId(response.Body), ProviderMetadata = NativeMediaOptions.Metadata(Id, Safe(response.Body, key)),
            Response = VideoInfo(response) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidJobId(operation)) throw new ProviderRequestException("Invalid Glio job reference.");
        var key = ApiKey();
        var reply = await JobAsync(HttpMethod.Get, JobPath(operation), null, key, headers, ct);
        var info = VideoInfo(reply);
        var safe = Safe(reply.Body, key);
        var metadata = NativeMediaOptions.Metadata(Id, safe);
        var status = Status(reply.Body);
        if (!Terminal(status)) return new VideoOperationPendingResult { Response = info, ProviderMetadata = metadata };
        if (status != "completed") return new VideoOperationErrorResult { Response = info, ProviderMetadata = metadata, Error = JobError(reply.Body, key) };

        var urls = OutputUrls(reply.Body);
        if (urls.Count == 0) return new VideoOperationErrorResult { Response = info, ProviderMetadata = metadata, Error = "Glio completed without a video." };
        var videos = await DownloadAsync(urls, "video", 50 * 1024 * 1024, ct);
        var delete = await DeleteAsync(operation, key);
        return new VideoOperationCompletedResult { Response = info, ProviderMetadata = NativeMediaOptions.Metadata(Id, new { status = safe, delete }),
            Videos = videos.Select(video => new VideoOperationVideoData { Type = "base64", Data = video.Data, MediaType = video.Mime }).ToArray() };
    }

    private static HeaderResponseData VideoInfo(JobReply result) => new() { Timestamp = DateTime.UtcNow, Headers = result.Headers };

    private static string ImageInput(string? url)
        => url?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) == true ? url
            : PublicMediaDelivery.RequirePublicHttpsUri(url).AbsoluteUri;

    private static string VideoInput(VideoFile file)
    {
        if (file is VideoFileUrl url) return PublicMediaDelivery.RequirePublicHttpsUri(url.Url).AbsoluteUri;
        if (string.IsNullOrWhiteSpace(file.Data) || string.IsNullOrWhiteSpace(file.MediaType)) throw new ProviderRequestException("Glio requires inline media or a public HTTPS URL.");
        return file.Data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? file.Data : $"data:{file.MediaType};base64,{file.Data}";
    }
}
