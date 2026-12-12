using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Synexa;

internal sealed partial class SynexaProvider : ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider,
    IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    private const int ImageLimit = 20 * 1024 * 1024;
    private const int AudioLimit = 25 * 1024 * 1024;
    private const int VideoLimit = 50 * 1024 * 1024;
    private static readonly HashSet<string> ImageControls = new(Controls, StringComparer.OrdinalIgnoreCase)
        { "response_format", "partial_images", "images" };
    private static readonly HashSet<string> SpeechControls = new(Controls, StringComparer.OrdinalIgnoreCase)
        { "response_format", "stream_format", "text" };
    private static readonly HashSet<string> TranscriptionControls = new(Controls, StringComparer.OrdinalIgnoreCase)
        { "file", "response_format", "timestamp_granularities", "timestamp_granularities[]" };
    private static readonly HashSet<string> VideoControls = new(Controls, StringComparer.OrdinalIgnoreCase) { "wait", "n" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request.Model, ImageInput(request.Prompt, request.Size, request.OutputFormat, request.AdditionalProperties),
            request.ResponseFormat == "url" && request.Stream != true, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var input = ImageInput(request.Prompt, request.Size, request.OutputFormat, request.AdditionalProperties);
        // The legacy adapter accepts a single image and mask; model-specific arrays can use native options.
        var image = request.ImageFiles?.FirstOrDefault() is { } file ? await CompatibleImageGeneration.DataImageAsync(file, ct)
            : ImageReference(request.Images?.FirstOrDefault());
        var mask = request.MaskFile is { } maskFile ? await CompatibleImageGeneration.DataImageAsync(maskFile, ct) : ImageReference(request.Mask);
        SetIf(input, "image", image);
        SetIf(input, "mask", mask);
        if (!input.ContainsKey("image")) throw new ProviderRequestException("Synexa image editing requires an image.");
        return await ImagesAsync(request.Model, input, urls: false, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(ImagesAsync(request.Model,
            ImageInput(request.Prompt, request.Size, request.OutputFormat, request.AdditionalProperties), false, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static Dictionary<string, JsonElement> ImageInput(string prompt, string? size, string? outputFormat,
        IReadOnlyDictionary<string, JsonElement>? options)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Synexa image predictions require a prompt.");
        var input = Read(Id, options, ImageControls);
        Set(input, "prompt", prompt);
        SetIf(input, "size", size);
        SetIf(input, "output_format", outputFormat);
        return input;
    }

    private static string? ImageReference(OpenAIImageReference? image)
    {
        if (image?.FileId is not null) throw new ProviderRequestException("Synexa image inputs require an image URL or inline data.", 422);
        return image?.ImageUrl;
    }

    private async Task<OpenAIImagesResponse> ImagesAsync(string model, Dictionary<string, JsonElement> input, bool urls,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (prediction, key) = await RunPredictionAsync(model, input, headers, ct);
        var outputs = Outputs(prediction);
        if (outputs.Length == 0) throw new JsonException("Synexa returned no image output.");
        var fallback = (Option(input, "output_format")?.ToLowerInvariant()) switch
        {
            "jpeg" or "jpg" => "image/jpeg", "webp" => "image/webp", _ => "image/png"
        };
        var result = new OpenAIImagesResponse { Created = Timestamp(prediction).ToUnixTimeSeconds(), OutputFormat = fallback[6..], Data = [] };
        using var delivery = clients.CreateClient(Assets);
        var remaining = ImageLimit;
        foreach (var output in outputs)
        {
            if (urls && IsWebUrl(output))
            {
                PublicMediaDelivery.RequirePublicHttpsUri(output);
                if (!output.Contains(key, StringComparison.Ordinal))
                {
#pragma warning disable CS0618 // The OpenAI generation response permits explicitly requested URLs.
                    result.Data.Add(new() { Url = output });
#pragma warning restore CS0618
                    continue;
                }
            }
            var (data, mime, bytes) = await ResolveMediaAsync(delivery, output, fallback, remaining, ct);
            remaining -= bytes;
            result.OutputFormat = mime[6..];
            result.Data.Add(new() { B64Json = data });
        }
        result.AdditionalProperties = NativeTextTask.Metadata(Id, new { prediction = SafeMedia(prediction, key, outputs) });
        return result;
    }

    public bool IsSpeechModel(string model) => model.Contains("tts", StringComparison.OrdinalIgnoreCase)
        || model.Contains("kokoro", StringComparison.OrdinalIgnoreCase) || model.Contains("text-to-speech", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase)
        || model.Contains("transcrib", StringComparison.OrdinalIgnoreCase) || model.Contains("speech-to-text", StringComparison.OrdinalIgnoreCase);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (data, mime, metadata) = await SynthesizeAsync(request, headers, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(data));
        content.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(content, metadata);
    }

    public async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (data, mime, metadata) = await SynthesizeAsync(request, headers, ct);
        yield return new SpeechStreamStartPart();
        yield return new SpeechAudioPart { Audio = data, AudioFormat = new() { Type = mime } };
        yield return new SpeechFinishPart { ProviderMetadata = metadata };
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var voice = request.Voice ?? request.Text.FirstOrDefault()?.Voice;
        if (request.Text.Any(part => part.Voice is not null && part.Voice != voice || part.ProviderOptions?.Count > 0))
            throw new ProviderRequestException("Synexa supports a single voice and request-level speech options per prediction.", 422);
        var options = ReadScoped(Id, request.ProviderOptions, SpeechControls);
        SetIf(options, "language", request.Language);
        return StreamSpeechAsync(new AudioSpeechRequest { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voice, Instructions = request.Instructions, Speed = request.Speed, ResponseFormat = request.OutputFormat?.Type,
            AdditionalProperties = options }, headers, ct);
    }

    private async Task<(string Data, string Mime, Dictionary<string, JsonElement> Metadata)> SynthesizeAsync(AudioSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Synexa speech requires text input.");
        var input = Read(Id, request.AdditionalProperties, SpeechControls);
        Set(input, "prompt", request.Input);
        SetIf(input, "voice", request.Voice);
        SetIf(input, "speed", request.Speed);
        SetIf(input, "instructions", request.Instructions);
        SetIf(input, "output_format", request.ResponseFormat);
        SetIf(input, "format", request.ResponseFormat);
        var fallback = (request.ResponseFormat ?? Option(input, "output_format") ?? Option(input, "format"))?.ToLowerInvariant() switch
        {
            "wav" or "wave" => "audio/wav", "flac" => "audio/flac", "ogg" => "audio/ogg", "opus" => "audio/opus",
            "aac" => "audio/aac", "pcm" => "audio/pcm", _ => "audio/mpeg"
        };
        var (prediction, key) = await RunPredictionAsync(request.Model, input, headers, ct);
        var outputs = Outputs(prediction);
        if (outputs.FirstOrDefault() is not { } output) throw new JsonException("Synexa returned no audio output.");
        using var delivery = clients.CreateClient(Assets);
        var (data, mime, _) = await ResolveMediaAsync(delivery, output, fallback, AudioLimit, ct);
        return (data, mime, Metadata(Id, new { prediction = SafeMedia(prediction, key, outputs) }));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await TranscribeAsync(model, await BoundedBase64Async(audio, AudioLimit, ct), mediaType, language, options, headers, ct);

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return new TranscriptionStreamStartPart();
        var result = await TranscribeAsync(request.Model, request.Audio, request.InputAudioFormat.Type, null,
            ReadScoped(Id, request.ProviderOptions, TranscriptionControls), headers, ct);
        if (request.IncludeRawChunks == true && result.ProviderMetadata is { } metadata)
            yield return new TranscriptionRawPart { RawValue = metadata[Id].GetProperty("prediction") };
        if (result.Text.Length > 0) yield return new TranscriptionDeltaPart { Delta = result.Text };
        yield return new TranscriptionFinishPart { Text = result.Text, Segments = result.Segments, Language = result.Language,
            DurationInSeconds = result.DurationInSeconds, ProviderMetadata = result.ProviderMetadata };
    }

    private async Task<TranscriptionResponse> TranscribeAsync(string model, string audio, string mediaType, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var input = Read(Id, options, TranscriptionControls);
        Set(input, "audio", AudioInput(audio, mediaType));
        if (!string.IsNullOrWhiteSpace(language)) Set(input, "language", language);
        var (prediction, key) = await RunPredictionAsync(model, input, headers, ct);
        // Predictions may echo the submitted audio in an input field.
        var safe = SafeMedia(prediction, key, [input["audio"].GetString()!]);
        var result = Property(safe, "output");
        return new()
        {
            Text = String(result, "transcription") ?? String(result, "transcript") ?? TextOutput(result),
            Language = String(result, "language") ?? Option(input, "language"), DurationInSeconds = Seconds(result, "duration"),
            Segments = Array(Property(result, "segments")).Select(segment => new TranscriptionSegment
            {
                Text = String(segment, "text") ?? "", StartSecond = Seconds(segment, "start") ?? 0, EndSecond = Seconds(segment, "end") ?? 0
            }).ToArray(),
            ProviderMetadata = Metadata(Id, new { prediction = safe }), Response = new() { Timestamp = Timestamp(safe).UtcDateTime, ModelId = model }
        };
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var input = ReadScoped(Id, request.ProviderOptions, VideoControls);
        Set(input, "prompt", request.Prompt);
        SetIf(input, "duration", request.Duration);
        SetIf(input, "resolution", request.Resolution);
        SetIf(input, "aspect_ratio", request.AspectRatio);
        SetIf(input, "fps", request.Fps);
        SetIf(input, "seed", request.Seed);
        SetIf(input, "generate_audio", request.GenerateAudio);
        SetIf(input, "image", VideoImage(request.Image));
        SetIf(input, "first_frame_image", VideoImage(request.FrameImages?.FirstOrDefault(frame => frame.FrameType == "first_frame")?.Image));
        SetIf(input, "last_frame_image", VideoImage(request.FrameImages?.FirstOrDefault(frame => frame.FrameType == "last_frame")?.Image));
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var prediction = await CreatePredictionAsync(client, request.Model, input, key, headers, ct);
        var operation = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new VideoOperation(PredictionId(prediction), request.Model), Json));
        var media = input.Where(field => (field.Key is "image" or "first_frame_image" or "last_frame_image") && field.Value.ValueKind == JsonValueKind.String)
            .Select(field => field.Value.GetString()!);
        return new() { Operation = operation, Warnings = request.N is > 1 ? [new { type = "unsupported", feature = "n" }] : [],
            Response = new() { Timestamp = Timestamp(prediction).UtcDateTime, ModelId = request.Model },
            ProviderMetadata = Metadata(Id, new { prediction = SafeMedia(prediction, key, Outputs(prediction).Concat(media)) }) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var state = DecodeOperation(operation);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var prediction = await NativeHttp.GetAsync<JsonElement>(client, PredictionPath(state.Id), Auth(key), ct);
        var outputs = Outputs(prediction);
        var metadata = Metadata(Id, new { prediction = SafeMedia(prediction, key, outputs) });
        var response = new HeaderResponseData { Timestamp = Timestamp(prediction).UtcDateTime, ModelId = state.Model };
        if (Failed(prediction)) return new VideoOperationErrorResult { Error = Error(prediction, key), ProviderMetadata = metadata, Response = response };
        if (Status(prediction) != "succeeded") return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = response };
        if (outputs.Length == 0) return new VideoOperationErrorResult { Error = "Synexa returned no video output.", ProviderMetadata = metadata, Response = response };
        using var delivery = clients.CreateClient(Assets);
        var videos = new List<VideoOperationVideoData>();
        var remaining = VideoLimit;
        foreach (var output in outputs)
        {
            var (data, mime, bytes) = await ResolveMediaAsync(delivery, output, "video/mp4", remaining, ct);
            remaining -= bytes;
            videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
        }
        return new VideoOperationCompletedResult { Videos = videos, Warnings = [], ProviderMetadata = metadata, Response = response };
    }

    private sealed record VideoOperation(string Id, string Model);

    private static VideoOperation DecodeOperation(string operation)
    {
        if (operation.Length <= 4096)
        {
            try
            {
                if (JsonSerializer.Deserialize<VideoOperation>(WebEncoders.Base64UrlDecode(operation), Json) is { } state
                    && ValidId(state.Id) && !string.IsNullOrWhiteSpace(state.Model)) return state;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        }
        throw new ProviderRequestException("Invalid Synexa video operation.");
    }

    private static string? VideoImage(VideoFile? image) => image switch
    {
        VideoFileUrl url => url.Url,
        { Data: { } data } => data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? data : $"data:{image.MediaType ?? "image/png"};base64,{data}",
        _ => null
    };

    private static double? Seconds(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } time
        && time.TryGetDouble(out var seconds) && double.IsFinite(seconds) ? seconds : null;

    private static DateTimeOffset Timestamp(JsonElement raw) => DateTimeOffset.TryParse(String(raw, "completed_at") ?? String(raw, "created_at"), out var value)
        ? value : DateTimeOffset.UtcNow;

    private static bool IsWebUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";

    private static string[] Outputs(JsonElement prediction)
    {
        var values = MediaStrings(Property(prediction, "output")).Distinct(StringComparer.Ordinal).Take(17).ToArray();
        return values.Length <= 16 ? values : throw new JsonException("Synexa returned too many media outputs.");
    }

    private static IEnumerable<string> MediaStrings(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String when value.GetString() is { } text && (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || IsWebUrl(text) || LooksLikeBase64(text)) => [text],
        JsonValueKind.Array => value.EnumerateArray().SelectMany(MediaStrings),
        JsonValueKind.Object when String(value, "url") is { } url && IsWebUrl(url) => [url],
        JsonValueKind.Object => value.EnumerateObject().SelectMany(field => MediaStrings(field.Value)),
        _ => []
    };

    private static bool LooksLikeBase64(string text) => text.Length >= 4 && text.Length % 4 == 0
        && text.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '+' or '/' or '=');

    private static JsonElement SafeMedia(JsonElement prediction, string key, IEnumerable<string> media)
        => SafeMediaResult(AgentWireMetadata.Safe(prediction), key, media.Concat(MediaStrings(Property(prediction, "input"))
            .Where(value => value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || IsWebUrl(value))));

    private static async Task<(string Data, string Mime, int Bytes)> ResolveMediaAsync(HttpClient delivery, string output, string fallback, int limit, CancellationToken ct)
    {
        if (limit <= 0) throw new ProviderRequestException("Synexa media exceeds the inline size limit.", 413);
        ct.ThrowIfCancellationRequested();
        string data, mime;
        if (IsWebUrl(output)) (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, output, fallback, limit, ct);
        else
        {
            data = output;
            mime = fallback;
            if (output.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var separator = output.IndexOf(',');
                if (separator is < 13 or > 127 || !output[..separator].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                    throw new JsonException("Synexa returned an invalid media data URL.");
                mime = output[5..(separator - 7)].ToLowerInvariant();
                data = output[(separator + 1)..];
            }
            if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mime, out var type) || type.Parameters.Count > 0
                || !mime.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase))
                throw new JsonException("Synexa returned an unexpected media type.");
            if (data.Length > 4L * ((limit + 2L) / 3)) throw new ProviderRequestException("Synexa media exceeds the inline size limit.", 413);
            if (!System.Buffers.Text.Base64.IsValid(data, out var decoded) || decoded == 0)
                throw new JsonException("Synexa returned invalid base64 media.");
            if (decoded > limit) throw new ProviderRequestException("Synexa media exceeds the inline size limit.", 413);
            return (data, mime, decoded);
        }
        var bytes = data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
        if (bytes <= 0) throw new JsonException("Synexa returned empty media.");
        if (bytes > limit) throw new ProviderRequestException("Synexa media exceeds the inline size limit.", 413);
        return (data, mime, bytes);
    }

    private static string AudioInput(string audio, string mime)
    {
        if (audio.Length > 4L * ((AudioLimit + 2L) / 3) + 128) throw new ProviderRequestException("Synexa audio is too large.", 413);
        if (audio.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = audio.IndexOf(',');
            if (comma is < 13 or > 127 || !audio[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Synexa requires an audio base64 data URL.");
            mime = audio[5..(comma - 7)];
            audio = audio[(comma + 1)..];
        }
        mime = mime.ToLowerInvariant() switch { "mp3" => "audio/mpeg", "wav" => "audio/wav", "flac" => "audio/flac", "ogg" => "audio/ogg", _ => mime };
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mime, out var type) || type.Parameters.Count > 0
            || type.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true) throw new ProviderRequestException("Invalid Synexa audio media type.", 415);
        if (!System.Buffers.Text.Base64.IsValid(audio, out var bytes) || bytes == 0) throw new ProviderRequestException("Synexa requires base64 audio.");
        if (bytes > AudioLimit) throw new ProviderRequestException("Synexa audio is too large.", 413);
        return $"data:{type.MediaType};base64,{audio}";
    }
}
