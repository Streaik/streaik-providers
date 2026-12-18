using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Simplismart;

internal sealed partial class SimplismartProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "stream", "streaming", "partial_images", "response_format", "output_format", "files", "image", "images", "mask" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "audio_data", "file", "stream", "streaming", "response_format", "prompt" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != Flux) throw new ProviderRequestException("Select Simplismart's infer/flux model for image generation.", 422);
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("Simplismart Flux requires a prompt.");
        if (request.N is <= 0) throw new ProviderRequestException("n must be positive.");

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        if (request.N is { } n) NativeMediaOptions.Set(payload, "num_images_per_prompt", n);
        if (!string.IsNullOrWhiteSpace(request.Size))
        {
            var size = request.Size.Split('x', StringSplitOptions.TrimEntries);
            if (size.Length != 2 || !int.TryParse(size[0], out var width) || !int.TryParse(size[1], out var height) || width <= 0 || height <= 0)
                throw new ProviderRequestException("Simplismart Flux size must be WIDTHxHEIGHT.");
            NativeMediaOptions.Set(payload, "width", width);
            NativeMediaOptions.Set(payload, "height", height);
        }

        var (raw, _) = await InferAsync("model/" + Flux, payload, headers, ct);
        var images = Array(Property(raw, "images")).Select(image => image.ValueKind == JsonValueKind.String ? image.GetString() : null).ToArray();
        if (images.Length == 0 || images.Any(image => string.IsNullOrWhiteSpace(image) || !System.Buffers.Text.Base64.IsValid(image)))
            throw new JsonException("Simplismart Flux did not return valid base64 images.");
        var native = NativeMediaOptions.SafeMediaResult(raw, ApiKey(), images.Select(image => image!));
        return new()
        {
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = "png", Size = request.Size,
            Data = images.Select(image => new OpenAIImageData { B64Json = image }).ToList(),
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, native), Json) }
        };
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Simplismart Flux does not support image editing.", 422);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        // Flux buffers the result. Emit completed events only; it has no partial-image transport.
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data!)
        {
            ct.ThrowIfCancellationRequested();
            yield return NativeMediaOptions.CompletedImage(result, edit: false, image.B64Json!);
        }
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Simplismart Flux does not support image editing.", 422);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => TranscribeCoreAsync(model, audio, language, null, options, headers, ct);

    private async Task<TranscriptionResponse> TranscribeCoreAsync(string model, Stream audio, string? language, string? prompt,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select a Simplismart Whisper transcription model.", 422);
        var payload = NativeMediaOptions.Read(Id, options, TranscriptionControls);
        var data = await BoundedBase64Async(audio, 25 * 1024 * 1024, ct);
        if (data.Length == 0) throw new ProviderRequestException("Simplismart Whisper requires nonempty audio.");
        NativeMediaOptions.Set(payload, "audio_data", data);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(payload, "language", language);
        else payload.TryAdd("language", JsonSerializer.SerializeToElement("en"));
        if (!string.IsNullOrWhiteSpace(prompt)) NativeMediaOptions.Set(payload, "initial_prompt", prompt);
        payload.TryAdd("task", JsonSerializer.SerializeToElement("transcribe"));
        NativeMediaOptions.Set(payload, "streaming", false);

        var path = model == WhisperV3 ? WhisperV3 : WhisperV2;
        var (raw, upstream) = await InferAsync("model/" + path, payload, headers, ct);
        var transcript = Property(raw, "transcription");
        var nativeSegments = Property(raw, "segments");
        if (transcript.ValueKind != JsonValueKind.Array && nativeSegments.ValueKind != JsonValueKind.Array)
            throw new JsonException("Simplismart Whisper did not return a transcript.");
        var segments = Array(nativeSegments).Where(segment => segment.ValueKind == JsonValueKind.Object)
            .Select(segment => new TranscriptionSegment { Text = String(segment, "text") ?? "", StartSecond = Number(segment, "start") ?? 0,
                EndSecond = Number(segment, "end") ?? 0 }).ToArray();
        var text = string.Concat(Array(transcript).Where(chunk => chunk.ValueKind == JsonValueKind.String).Select(chunk => chunk.GetString()));
        var body = NativeMediaOptions.SafeMediaResult(raw, ApiKey(), [data]);
        return new()
        {
            Text = string.IsNullOrWhiteSpace(text) ? string.Concat(segments.Select(segment => segment.Text)) : text,
            Language = String(raw, "language"), DurationInSeconds = Number(raw, "duration") ?? Number(raw, "request_time"),
            Segments = segments, ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { Body = body, ModelId = model, Timestamp = DateTime.UtcNow,
                Headers = upstream.Where(entry => entry.Value is not null).ToDictionary(entry => entry.Key, entry => entry.Value!) }
        };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var format = request["response_format"].ToString().Trim().ToLowerInvariant();
        var stream = string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase);
        if (format is not ("" or "json" or "text" or "verbose_json") || stream && format is not ("" or "json"))
            throw new ProviderRequestException("Unsupported Simplismart transcription response format.");
        if (request.Keys.Any(name => name is "chunking_strategy" or "include" or "include[]"
            or "known_speaker_names" or "known_speaker_names[]" or "known_speaker_references" or "known_speaker_references[]"))
            throw new ProviderRequestException("Simplismart does not support OpenAI chunking, include, or known speaker fields.");
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Simplismart Whisper requires one audio file.");

        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in request)
        {
            if (TranscriptionControls.Contains(name) || name == "language") continue;
            try
            {
                options[name] = name is Id or "providerOptions" ? JsonSerializer.Deserialize<JsonElement>(value.ToString())
                    : JsonSerializer.SerializeToElement(value.ToString());
            }
            catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
        }
        await using var audio = file.OpenReadStream();
        var result = await TranscribeCoreAsync(model, audio, request["language"], request["prompt"], options, headers, ct);
        HttpContent content;
        if (stream)
        {
            var delta = string.IsNullOrWhiteSpace(result.Text) ? "" : Frame(new OpenAITranscriptionTextDelta { Delta = result.Text });
            content = new StringContent(delta + Frame(new OpenAITranscriptionTextDone { Text = result.Text }), Encoding.UTF8, "text/event-stream");
        }
        else if (format == "text") content = new StringContent(result.Text);
        else if (format == "verbose_json") content = JsonContent.Create(new
        {
            task = "transcribe", text = result.Text, language = result.Language ?? "",
            duration = result.DurationInSeconds ?? result.Segments.LastOrDefault()?.EndSecond ?? 0,
            segments = result.Segments.Select((segment, i) => new { id = i, start = segment.StartSecond, end = segment.EndSecond, text = segment.Text }),
            providerMetadata = result.ProviderMetadata
        }, options: Json);
        else content = JsonContent.Create(new { text = result.Text, providerMetadata = result.ProviderMetadata }, options: Json);
        return new(HttpStatusCode.OK) { Content = content };

        static string Frame<T>(T value) => $"data: {JsonSerializer.Serialize(value, Json)}\n\n";
    }

    private static float? Number(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetSingle(out var number) && float.IsFinite(number) ? number : null;
}
