using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AICreditsProvider
{
    private static readonly HashSet<string> ImageReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "response_format", "stream", "partial_images", "images", "image", "mask" };
    private static readonly HashSet<string> SpeechReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "response_format", "stream_format", "stream" };
    private static readonly HashSet<string> TranscriptionReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "input_audio", "response_format", "responseFormat", "stream" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt) || request.N is <= 0 or > 10)
            throw new ProviderRequestException("AICredits requires an image prompt and between one and ten outputs.");
        var payload = Fields(request.AdditionalProperties, ImageReserved);
        payload["model"] = request.Model;
        payload["prompt"] = request.Prompt;
        payload["response_format"] = "b64_json";
        if (request.N is { } count) payload["n"] = count;
        if (request.Size is { } size) payload["size"] = size;
        if (request.Style is { } style) payload["style"] = style;
        if (request.Quality is { } quality) payload["quality"] = quality;
        if (request.Background is { } background) payload["background"] = background;
        if (request.OutputFormat is { } output) payload["output_format"] = output;
        if (request.OutputCompression is { } compression) payload["output_compression"] = compression;
        if (request.Moderation is { } moderation) payload["moderation"] = moderation;
        if (request.User is { } user) payload["user"] = user;

        using var client = CreateClient();
        var body = await NativeHttp.PostAsync<Dictionary<string, object?>, JsonElement>(client, "v1/images/generations", payload, Bearer(ApiKey()), headers, Json, ct);
        var result = body.Deserialize<OpenAIImagesResponse>(Json) ?? throw new JsonException("Missing AICredits image response.");
        if (result.Data is not { Count: > 0 and <= 10 }) throw new JsonException("Missing or invalid AICredits image data.");
        using var delivery = CreateClient(Delivery);
        var remaining = MediaLimit;
        foreach (var image in result.Data)
        {
#pragma warning disable CS0618
            if (string.IsNullOrWhiteSpace(image.B64Json) && image.Url is { Length: > 0 } url)
            {
                var downloaded = await PublicMediaDelivery.DownloadAsync(delivery, url, "image/png", remaining, ct);
                image.B64Json = downloaded.Data;
                result.OutputFormat ??= downloaded.Mime.Split('/')[1];
            }
            image.Url = null;
#pragma warning restore CS0618
            if (image.B64Json is not { Length: > 0 } encoded) throw new JsonException("AICredits returned no image content.");
            remaining -= encoded.Length / 4 * 3 - (encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0);
            if (remaining < 0) throw new ProviderRequestException("Image output exceeds the inline size limit.", 413);
        }
        if (result.Created == 0) result.Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        result.Background ??= request.Background;
        result.OutputFormat ??= request.OutputFormat ?? "png";
        result.Quality ??= request.Quality;
        result.Size ??= request.Size;
        var metadata = ToObject(body);
        foreach (var image in metadata["data"]!.AsArray().OfType<JsonObject>()) image.Remove("b64_json");
        (result.AdditionalProperties ??= new())["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, metadata), Json);
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("AICredits does not support image editing.", 422);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        var images = result.Data!;
        foreach (var image in images)
        {
            ct.ThrowIfCancellationRequested();
            result.Data = [image];
            yield return NativeMediaOptions.CompletedImage(result, edit: false);
        }
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("AICredits does not support image editing.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = Fields(request.AdditionalProperties, SpeechReserved);
        var voice = request.Voice ?? (payload.TryGetValue("voice", out var supplied) && supplied is JsonElement { ValueKind: JsonValueKind.String } json ? json.GetString() : null);
        if (string.IsNullOrWhiteSpace(voice) || string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 4096)
            throw new ProviderRequestException("AICredits requires a voice and speech input of 1 to 4,096 characters.");
        payload["model"] = request.Model;
        payload["input"] = request.Input;
        payload["voice"] = voice;
        if (request.ResponseFormat is { } format) payload["response_format"] = format;
        if (request.Speed is { } speed) payload["speed"] = speed;
        if (request.Instructions is { } instructions) payload["instructions"] = instructions;

        using var client = CreateClient();
        using var result = await SendAsync(client, HttpMethod.Post, "v1/audio/speech", JsonContent.Create(payload, options: Json), "Bearer", ApiKey(), headers, ct);
        var audio = result.Content;
        audio.Headers.ContentType ??= new(request.ResponseFormat?.ToLowerInvariant() switch
        { "opus" => "audio/opus", "aac" => "audio/aac", "flac" => "audio/flac", "wav" => "audio/wav", "pcm" => "application/octet-stream", _ => "audio/mpeg" });
        var upstream = result.Headers.Concat(audio.Headers).ToDictionary(h => h.Key, h => (string?)string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        var metadata = NativeMediaOptions.Metadata(Id, new { status_code = (int)result.StatusCode,
            content_type = audio.Headers.ContentType.MediaType, content_length = audio.Headers.ContentLength, headers = NativeHttp.SafeResponseMetadataHeaders(upstream) });
        result.Content = null;
        return new SpeechProviderResponse(audio, metadata);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        // The OpenAI multipart adapter receives native option envelopes as JSON strings.
        var decoded = options?.ToDictionary();
        foreach (var name in new[] { Id, "providerOptions" })
        {
            if (decoded?.TryGetValue(name, out var option) != true || option.ValueKind != JsonValueKind.String) continue;
            try { decoded[name] = JsonSerializer.Deserialize<JsonElement>(option.GetString()!); }
            catch (JsonException) { throw new ProviderRequestException($"AICredits {name} must be a JSON object."); }
        }
        var payload = Fields(decoded, TranscriptionReserved);
        if (payload.TryGetValue("temperature", out var value) && value is JsonElement { ValueKind: JsonValueKind.String } temperature)
        {
            if (!double.TryParse(temperature.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
                throw new ProviderRequestException("AICredits transcription temperature must be numeric.");
            payload["temperature"] = number;
        }
        payload["model"] = model;
        payload["input_audio"] = new { data = await BoundedBase64Async(audio, MediaLimit, ct), format = AudioFormat(mediaType, fileName) };
        if (!string.IsNullOrWhiteSpace(language)) payload["language"] = language;
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "v1/audio/transcriptions", payload, Bearer(ApiKey()), headers, Json, ct);
        var segments = Array(Property(body, "segments")).Where(item => !string.IsNullOrWhiteSpace(String(item, "text"))).Select(item =>
        {
            var start = Seconds(item, "start") ?? 0;
            return new TranscriptionSegment { Text = String(item, "text")!, StartSecond = start, EndSecond = Math.Max(start, Seconds(item, "end") ?? start) };
        }).ToArray();
        return new() { Text = String(body, "text") ?? string.Join(' ', segments.Select(s => s.Text)), Segments = segments,
            Language = String(body, "language"), DurationInSeconds = Seconds(body, "duration"), ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = body,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(h => h.Value is not null).ToDictionary(h => h.Key, h => h.Value!) } };
    }

    private static Dictionary<string, object?> Fields(IReadOnlyDictionary<string, JsonElement>? options, HashSet<string> reserved)
        => NativeMediaOptions.Read(Id, options, reserved).ToDictionary(p => p.Key, p => (object?)p.Value);

    private static float? Seconds(JsonElement body, string name)
        => Property(body, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetSingle(out var number) && float.IsFinite(number) ? number : null;

    private static string AudioFormat(string mediaType, string fileName)
    {
        var extension = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        if (extension is "mp3" or "mp4" or "m4a" or "wav" or "webm" or "ogg" or "flac" or "mpeg" or "mpga" or "oga") return extension;
        return mediaType.Split(';', 2)[0].Trim().ToLowerInvariant() switch
        { "audio/mpeg" or "audio/mp3" => "mp3", "audio/mp4" or "audio/x-m4a" => "m4a", "audio/wav" or "audio/x-wav" => "wav",
            "audio/webm" => "webm", "audio/ogg" => "ogg", "audio/flac" => "flac", _ => "mp3" };
    }
}
