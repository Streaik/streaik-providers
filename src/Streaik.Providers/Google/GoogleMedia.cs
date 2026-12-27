using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GoogleGeminiProvider : IEmbeddingsProvider, IImageProvider, ISpeechProvider, ITranscriptionProvider, IVideoProvider
{
    private const int InlineLimit = 32 * 1024 * 1024;

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.Model = NormalizeModel(request.Model);
        using var client = CreateClient();
        var key = ApiKey();
        return await NativeHttp.PostAsync<OpenAIEmbeddingRequest, OpenAIEmbeddingResponse>(client, "v1beta/openai/embeddings", request,
            outgoing => outgoing.Authorization = new("Bearer", key), headers, Json, ct);
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = NormalizeModel(request.Model);
        var imagen = model.StartsWith("imagen-", StringComparison.OrdinalIgnoreCase);
        var mime = imagen && request.OutputFormat is null ? "image/png" : ImageMime(request.OutputFormat);
        var count = request.N ?? 1;
        var format = GoogleImageFormat(request.Size, mime, request.AdditionalProperties);
        if (imagen)
        {
            if (count is < 1 or > 4) throw new ProviderRequestException("Imagen requires n between 1 and 4.");
            var (predictions, responseHeaders) = await PostGoogleMediaAsync($"v1beta/models/{model}:predict", new JsonObject
            {
                ["instances"] = new JsonArray(new JsonObject { ["prompt"] = request.Prompt }),
                ["parameters"] = new JsonObject { ["sampleCount"] = count, ["aspectRatio"] = format["aspect_ratio"]?.DeepClone(),
                    ["outputOptions"] = new JsonObject { ["mimeType"] = mime } }
            }, ct);
            return ImageResult(Array(Property(predictions, "predictions")).Select(x => String(x, "bytesBase64Encoded")), mime,
                predictions, responseHeaders);
        }
        if (count != 1) throw new ProviderRequestException("Gemini image generation requires n=1.");
        return await GeminiImageAsync(model, new JsonArray(TextPart(request.Prompt)), format, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = NormalizeModel(request.Model);
        if (model.StartsWith("imagen-", StringComparison.OrdinalIgnoreCase) || request.Mask is not null || request.MaskFile is not null || request.N is not (null or 1))
            throw new ProviderRequestException("Use a Gemini image model for unmasked editing with n=1.", 422);
        var input = new JsonArray(TextPart(request.Prompt));
        foreach (var reference in request.Images ?? []) input.Add(GoogleImagePart(reference.ImageUrl, null));
        foreach (var file in request.ImageFiles ?? [])
        {
            await using var source = file.OpenReadStream();
            input.Add(GoogleImagePart(await BoundedBase64Async(source, InlineLimit, ct), file.ContentType));
        }
        if (input.Count == 1) throw new ProviderRequestException("At least one image is required.");
        return await GeminiImageAsync(model, input, GoogleImageFormat(request.Size, ImageMime(request.OutputFormat), request.AdditionalProperties), ct);
    }

    private async Task<OpenAIImagesResponse> GeminiImageAsync(string model, JsonArray input, JsonObject format, CancellationToken ct)
    {
        var body = new JsonObject { ["model"] = model, ["input"] = input, ["response_format"] = format, ["store"] = false };
        var key = ApiKey();
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, InteractionsPath) { Content = JsonContent.Create(body, options: Json) };
        GoogleAuth(key, revision: true)(request.Headers);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode && _logger.IsEnabled(LogLevel.Debug))
            await LogGeminiImageRejectionAsync(response, model, key, ct);
        response.EnsureSuccessStatusCode();
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var images = OutputParts(result).Where(x => String(x, "type") == "image").ToArray();
        var output = ImageResult(images.Select(x => String(x, "data")),
            images.Select(x => String(x, "mime_type")).FirstOrDefault() ?? format["mime_type"]!.ToString(),
            result, NativeHttp.SafeResponseMetadataHeaders(response));
        NativeUsageObserver?.Invoke(Property(result, "usage"), null, null);
        return output;
    }

    private async Task LogGeminiImageRejectionAsync(HttpResponseMessage response, string model, string key, CancellationToken ct)
    {
        const int maxErrorBytes = 8192;
        var detail = "No readable Google error message.";
        try
        {
            // Error bodies are untrusted. Read a bounded Google error envelope, never the raw body or the request.
            var buffer = new byte[maxErrorBytes + 1];
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
            if (length is > 0 and <= maxErrorBytes)
            {
                using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
                if (String(Property(document.RootElement, "error"), "message") is { Length: > 0 } message)
                {
                    message = message.Replace(key, "[redacted]", StringComparison.Ordinal);
                    detail = new string(message.Take(1024).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
                }
            }
        }
        catch (Exception error) when (error is JsonException or IOException or HttpRequestException) { /* Preserve the original HTTP status. */ }
        _logger.LogDebug("Gemini image request for {Model} rejected (HTTP {Status}): {Detail}", model, (int)response.StatusCode, detail);
    }

    private static OpenAIImagesResponse ImageResult(IEnumerable<string?> values, string mime, JsonElement result, Dictionary<string, string> headers)
    {
        var images = values.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => new OpenAIImageData { B64Json = x }).ToList();
        if (images.Count == 0) throw new JsonException("Google did not return an image.");
        return ImageProviderUsage.Capture(new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = images,
            OutputFormat = mime == "image/jpeg" ? "jpeg" : mime.Split('/')[^1] }, WithoutGoogleMedia(result), headers, Property(result, "usage"));
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakInteractionAsync(request, ct);

    internal Task<HttpResponseMessage> SpeakChatAsync(AudioSpeechRequest request, JsonElement options, CancellationToken ct)
        => SpeakInteractionAsync(request, ct, chat: true, nativeFormat: DedicatedChatFormat(options, "audio"));

    private async Task<HttpResponseMessage> SpeakInteractionAsync(AudioSpeechRequest request, CancellationToken ct,
        bool chat = false, JsonElement? nativeFormat = null)
    {
        if (request.Speed is not (null or 1)) throw new ProviderRequestException("Gemini speech does not support an explicit speed multiplier.", 422);
        var modelAndVoice = request.Model.Split(':', 2);
        var model = NormalizeModel(modelAndVoice[0]);
        if (GoogleModelIds.IsLyria(model)) return await GenerateLyriaAsync(model, request, nativeFormat, ct);
        var voice = modelAndVoice.Length == 2 ? modelAndVoice[1] : request.Voice;
        var output = request.ResponseFormat?.ToLowerInvariant();
        if (output is not (null or "pcm" or "wav")) throw new ProviderRequestException("Gemini speech supports pcm or wav on compatible routes.", 422);
        var body = new JsonObject();
        if (request.AdditionalProperties is not null)
            foreach (var (name, value) in request.AdditionalProperties)
                if (name is "generation_config" or "service_tier") body[name] = Copy(value);
        var generation = body["generation_config"] as JsonObject;
        if (generation is null) body["generation_config"] = generation = new JsonObject();
        if (generation["structured_speech_config"] is null)
            generation["speech_config"] ??= new JsonArray(new JsonObject { ["voice"] = string.IsNullOrWhiteSpace(voice) ? "Kore" : voice });
        body["model"] = model;
        body["input"] = StructuredSpeechInput(request.Input) ?? JsonValue.Create(string.IsNullOrWhiteSpace(request.Instructions)
            ? request.Input : request.Instructions + "\n\n" + request.Input);
        body["store"] = false;
        var responseFormat = new JsonObject { ["type"] = "audio" };
        var defaultsToWav = model is "gemini-3.8-flash-tts" or "gemini-3.8-flash-lite-tts";
        if (defaultsToWav && output == "pcm") responseFormat["mime_type"] = "audio/l16";
        body["response_format"] = nativeFormat is { } format ? Copy(format) : responseFormat;
        var (result, responseHeaders) = await PostGoogleMediaAsync(InteractionsPath, body, ct, revision: true);
        var audioParts = OutputParts(result).Where(x => String(x, "type") == "audio").ToArray();
        var bytes = chat ? ChatMediaBytes(JsonSerializer.SerializeToElement(JoinChatMedia("audio", [..audioParts]), Json))
            : audioParts.SelectMany(x => Convert.FromBase64String(String(x, "data") ?? throw new JsonException("Missing Google audio data."))).ToArray();
        if (bytes.Length is 0 or > InlineLimit) throw new JsonException("Invalid Google audio output length.");
        var wave = bytes.Length >= 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8);
        var mime = wave ? "audio/wav" : String(audioParts.FirstOrDefault(), "mime_type") ?? "audio/L16";
        if (chat) (bytes, mime) = PlayableGoogleAudio(bytes, audioParts[0]);
        else if (output == "wav" && mime.StartsWith("audio/l16", StringComparison.OrdinalIgnoreCase))
        {
            var rate = audioParts.Select(x => String(x, "mime_type")).FirstOrDefault()?.Split(';').Skip(1)
                .Select(x => x.Trim()).FirstOrDefault(x => x.StartsWith("rate=", StringComparison.OrdinalIgnoreCase));
            bytes = WrapPcmAsWave(bytes, rate is not null && int.TryParse(rate[5..], out var samples) && samples is > 0 and <= 192000 ? samples : 24000);
            mime = "audio/wav";
        }
        return SpeechResult(bytes, mime, body, result, responseHeaders);
    }

    private async Task<HttpResponseMessage> GenerateLyriaAsync(string model, AudioSpeechRequest request, JsonElement? nativeFormat, CancellationToken ct)
    {
        var format = request.ResponseFormat?.ToLowerInvariant();
        var supportsWav = model is GoogleModelIds.Lyria35 or GoogleModelIds.Lyria4;
        if (format is not (null or "mp3") && !(format == "wav" && supportsWav))
            throw new ProviderRequestException(supportsWav ? "This Lyria model supports mp3 or wav." : "Lyria 3 Clip supports mp3.", 422);
        if (nativeFormat is not null && !supportsWav)
            throw new ProviderRequestException("Lyria 3 Clip uses the default MP3 output format.", 422);
        var body = new JsonObject { ["model"] = model, ["input"] = string.IsNullOrWhiteSpace(request.Instructions)
            ? request.Input : request.Instructions + "\n\n" + request.Input, ["store"] = false };
        if (nativeFormat is { } native) body["response_format"] = Copy(native);
        else if (format == "wav") body["response_format"] = new JsonObject { ["type"] = "audio", ["mime_type"] = "audio/wav" };
        var (result, responseHeaders) = model == GoogleModelIds.Lyria4 ? await PostLyria4JsonAsync(InteractionsPath, body, ct, revision: true)
            : await PostGoogleMediaAsync(InteractionsPath, body, ct, revision: true);
        if (String(result, "status") is not (null or "completed") || Property(result, "error").ValueKind == JsonValueKind.Object)
            throw InteractionFailed();
        var audio = OutputParts(result).LastOrDefault(part => String(part, "type") == "audio" && String(part, "data") is { Length: > 0 });
        var data = String(audio, "data") ?? throw new JsonException("Google did not return Lyria audio.");
        var limit = model == GoogleModelIds.Lyria4 ? LyriaAudioLimit : InlineLimit;
        if (data.Length > (limit + 2) / 3 * 4) throw new JsonException("Lyria audio exceeds the inline audio limit.");
        var bytes = Convert.FromBase64String(data);
        if (bytes.Length == 0 || bytes.Length > limit) throw new JsonException("Invalid Lyria audio output length.");
        var mime = String(audio, "mime_type") switch
        {
            "audio/mp3" or "audio/mpeg" => "audio/mpeg",
            "audio/wav" or "audio/x-wav" => "audio/wav",
            null => bytes.Length >= 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8)
                ? "audio/wav" : "audio/mpeg",
            _ => throw new JsonException("Google returned an unsupported Lyria audio format.")
        };
        return SpeechResult(bytes, mime, body, result, responseHeaders, LyriaRequestCost(model));
    }

    private SpeechProviderResponse SpeechResult(byte[] audio, string mime, JsonObject request, JsonElement result,
        Dictionary<string, string> headers, decimal? cost = null)
    {
        var content = new ByteArrayContent(audio);
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(mime, out var type) ? type : new("audio/L16");
        var metadata = result.EnumerateObject().Where(field => field.Name is "usage" or "model" or "service_tier")
            .ToDictionary(field => field.Name, field => field.Value);
        if (Property(result, "service_tier").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined && request["service_tier"] is JsonValue tier)
            metadata["service_tier"] = JsonSerializer.SerializeToElement(tier, Json);
        NativeUsageObserver?.Invoke(Property(result, "usage"), cost, null);
        return new(content, ReportedProviderCost.Attach(metadata.Count == 0 ? null : new() { ["google"] = JsonSerializer.SerializeToElement(metadata, Json) }, cost))
        { RequestBody = request, ResponseBody = WithoutGoogleMedia(result), ResponseHeaders = headers, Usage = MediaHttp.NativeUsage(result) };
    }

    private static JsonNode? StructuredSpeechInput(string input)
    {
        if (input is null || !input.AsSpan().TrimStart().StartsWith("[", StringComparison.Ordinal)) return null;
        try
        {
            using var document = JsonDocument.Parse(input);
            return IsStructuredSpeechInput(document.RootElement) ? Copy(document.RootElement) : null;
        }
        catch (JsonException) { return null; }
    }

    internal static bool IsStructuredSpeechInput(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() == 0) return false;
        return String(input[0], "type") == "user_input"
            ? input.EnumerateArray().All(step => String(step, "type") == "user_input" && HasOnly(step, "type", "content") && TextParts(Property(step, "content")))
            : TextParts(input);

        static bool TextParts(JsonElement parts) => parts.ValueKind == JsonValueKind.Array && parts.GetArrayLength() > 0 &&
            parts.EnumerateArray().All(part => String(part, "type") == "text" && !string.IsNullOrWhiteSpace(String(part, "text")) &&
                HasOnly(part, "type", "text", "annotations") && (!part.TryGetProperty("annotations", out var annotations) ||
                annotations.ValueKind == JsonValueKind.Array && annotations.GetArrayLength() <= 1 && annotations.EnumerateArray().All(annotation =>
                    String(annotation, "type") == "speech_metadata" && HasOnly(annotation, "type", "speaker", "style") &&
                    (!annotation.TryGetProperty("speaker", out var speaker) || speaker.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(speaker.GetString())) &&
                    (!annotation.TryGetProperty("style", out var style) || style.ValueKind == JsonValueKind.String))));

        static bool HasOnly(JsonElement element, params string[] keys) => element.ValueKind == JsonValueKind.Object &&
            element.EnumerateObject().All(property => keys.Contains(property.Name));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var native = NormalizeModel(model);
        if (IsLiveTranscriptionModel(native)) throw new ProviderRequestException("This Google transcription model requires a Real-time session.", 422);
        if (!mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("Gemini transcription requires audio.", 422);
        if (GoogleModelIds.IsBatchTranscription(native)) return await TranscribeDedicatedAsync(native, audio, mediaType, language, options, ct);
        var prompt = "Generate a transcript of the speech. Do not include any other text.";
        if (!string.IsNullOrWhiteSpace(language)) prompt += " The expected spoken language is " + language + ".";
        if (options?.TryGetValue("prompt", out var hint) == true && hint.ValueKind == JsonValueKind.String) prompt += " Context: " + hint.GetString();
        var body = new JsonObject();
        if (options is not null)
            foreach (var (name, value) in options)
                if (name is "generation_config" or "service_tier") body[name] = Copy(value);
        body["model"] = native;
        body["input"] = new JsonArray(TextPart(prompt), new JsonObject { ["type"] = "audio", ["mime_type"] = mediaType,
            ["data"] = await BoundedBase64Async(audio, InlineLimit, ct) });
        body["store"] = false;
        var (result, responseHeaders) = await PostGoogleMediaAsync(InteractionsPath, body, ct, revision: true);
        var text = InteractionText(result);
        var usage = Property(result, "usage");
        var cost = GoogleTranscriptionPricing.InteractionCost(native, result, usage, RequestedTier(options));
        NativeUsageObserver?.Invoke(usage, cost, null);
        return new() { Text = text, Language = language, Usage = TranscriptionJson.Usage(result),
            Response = new() { Timestamp = DateTime.UtcNow, Headers = responseHeaders, Body = result },
            ProviderMetadata = ReportedProviderCost.Attach(usage.ValueKind == JsonValueKind.Object ? new() { ["google"] = usage } : null, cost) };
    }

    private async Task<(JsonElement Body, Dictionary<string, string> Headers)> PostGoogleMediaAsync<T>(string path, T body,
        CancellationToken ct, bool revision = false)
    {
        using var client = CreateClient();
        return await PostGoogleMediaAsync(client, path, body, ct, revision);
    }

    private async Task<(JsonElement Body, Dictionary<string, string> Headers)> PostGoogleMediaAsync<T>(HttpClient client, string path,
        T body, CancellationToken ct, bool revision)
    {
        using var request = NativeHttp.Post(path, body, GoogleAuth(ApiKey(), revision), new Dictionary<string, string>(), Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return (await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), NativeHttp.SafeResponseMetadataHeaders(response));
    }

    // Keep the native envelopes and annotations, but not another copy of audio/image bytes.
    private static JsonElement WithoutGoogleMedia(JsonElement result) => JsonSerializer.SerializeToElement(Inspect(result), Json);

    private static object Inspect(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Where(field => field.Name != "bytesBase64Encoded"
                && !(field.Name == "data" && String(value, "type") is "audio" or "image"))
            .ToDictionary(field => field.Name, field => field.Name is "outputs" or "steps" or "content" or "predictions"
                ? Inspect(field.Value) : (object)field.Value),
        JsonValueKind.Array => value.EnumerateArray().Select(Inspect).ToArray(),
        _ => value
    };

    private Task<JsonElement> RunInteractionAsync(JsonObject body, CancellationToken ct) => PostGoogleJsonAsync(InteractionsPath, body, ct, revision: true);

    private async Task<JsonElement> PostGoogleJsonAsync(string path, JsonObject body, CancellationToken ct, bool revision = false)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<JsonObject, JsonElement>(client, path, body, GoogleAuth(ApiKey(), revision), new Dictionary<string, string>(), Json, ct);
    }

    private static string NormalizeModel(string model) => ResourceId(model.StartsWith("models/", StringComparison.Ordinal) ? model[7..] : model);
    private static JsonObject TextPart(string text) => new() { ["type"] = "text", ["text"] = text };
    private static IEnumerable<JsonElement> OutputParts(JsonElement result) => Array(Property(result, "steps"))
        .Where(step => String(step, "type") == "model_output").SelectMany(step => Array(Property(step, "content"))).Concat(Array(Property(result, "outputs")));
    private static string InteractionText(JsonElement result)
    {
        var parts = OutputParts(result).Where(x => String(x, "type") == "text").Select(x => String(x, "text")).Where(x => x is not null).ToArray();
        return parts.Length > 0 ? string.Concat(parts) : throw new JsonException("Missing Google text output.");
    }

    private static string ImageMime(string? value) => value?.ToLowerInvariant() switch
    {
        null or "jpg" or "jpeg" or "image/jpeg" => "image/jpeg", "png" or "image/png" => "image/png",
        "webp" or "image/webp" => "image/webp", _ => throw new ProviderRequestException("Unsupported image output format.", 422)
    };

    internal static JsonObject GoogleImageFormat(string? size, string mime, Dictionary<string, JsonElement>? options)
    {
        var format = new JsonObject { ["type"] = "image", ["mime_type"] = mime };
        if (options?.TryGetValue("aspect_ratio", out var ratio) == true) format["aspect_ratio"] = Copy(ratio);
        if (options?.TryGetValue("image_size", out var imageSize) == true) format["image_size"] = Copy(imageSize);
        if (size is not (null or "auto"))
        {
            if (size.ToUpperInvariant() is "1K" or "2K" or "4K") format["image_size"] ??= size.ToUpperInvariant();
            else if (size.Split('x') is [var w, var h] && int.TryParse(w, out var width) && int.TryParse(h, out var height) && width > 0 && height > 0)
            {
                format["aspect_ratio"] ??= width == height ? "1:1" : width > height ? "3:2" : "2:3";
                format["image_size"] ??= Math.Max(width, height) > 2048 ? "4K" : Math.Max(width, height) >= 2048 ? "2K" : "1K";
            }
            else throw new ProviderRequestException("Use a Google image size (1K, 2K, or 4K) or a width x height pair.", 422);
        }
        return format;
    }

    private static JsonObject GoogleImagePart(string? value, string? mime)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ProviderRequestException("Missing image reference.");
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0)
            return new() { ["type"] = "image", ["uri"] = value, ["mime_type"] = mime };
        if (value.StartsWith("data:", StringComparison.Ordinal))
        {
            var comma = value.IndexOf(',');
            if (comma < 0 || !value[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Expected an image data URL.");
            mime = value[5..(comma - 7)]; value = value[(comma + 1)..];
        }
        if (mime is null || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("Expected an image MIME type.");
        return new() { ["type"] = "image", ["mime_type"] = mime, ["data"] = value };
    }

    private static byte[] WrapPcmAsWave(byte[] pcm, int rate, int channels = 1)
    {
        using var stream = new MemoryStream(pcm.Length + 44);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(pcm.Length + 36); writer.Write("WAVEfmt "u8); writer.Write(16);
        writer.Write((short)1); writer.Write((short)channels); writer.Write(rate); writer.Write(rate * channels * 2); writer.Write((short)(channels * 2)); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(pcm.Length); writer.Write(pcm);
        return stream.ToArray();
    }
}
