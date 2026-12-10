using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AgenticsProvider
{
    private const int MediaLimit = 25 * 1024 * 1024;
    private static HashSet<string> Fields(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    public bool IsSpeechModel(string model) => model == "tts" || model.StartsWith("tts/", StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => model == "stt";

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select an Agentics TTS model.");
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, Fields("model", "input", "text", "stream", "stream_format", "output_base64"));
        NativeMediaOptions.Set(body, "text", request.Input);
        var nativeVoice = body.TryGetValue("voice", out var voice) && voice.ValueKind == JsonValueKind.String ? voice.GetString() : null;
        NativeMediaOptions.Set(body, "voice", request.Model.Length > 4 ? request.Model[4..] : request.Voice ?? nativeVoice ?? "female2");
        if (request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", speed);
        // Inline data is required for downstream speech framing.
        NativeMediaOptions.Set(body, "outputBase64", true);
        using var client = CreateClient();
        var key = ApiKey();
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "audio/tts", body, Bearer(key), headers, Json, ct);
        var data = String(raw, "audioData") ?? throw new JsonException("Agentics did not return audio.");
        var audio = new ByteArrayContent(Decode(data, MediaLimit));
        audio.Headers.ContentType = new((String(raw, "format") ?? request.ResponseFormat)?.ToLowerInvariant() switch
        {
            "wav" or "wave" => "audio/wav", "pcm" => "audio/pcm", "opus" or "ogg" => "audio/ogg", "flac" => "audio/flac",
            "aac" => "audio/aac", _ => "audio/mpeg"
        });
        return new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeMediaResult(raw, key, [data])));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select an Agentics STT model.");
        var native = NativeMediaOptions.Read(Id, options, Fields("model", "file", "stream", "response_format"));
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(native, "language", language);
        using var multipart = new MultipartFormDataContent();
        AddFile(multipart, "file", audio, mediaType, fileName);
        foreach (var (name, value) in native)
            multipart.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        using var client = CreateClient();
        var key = ApiKey();
        using var response = await SendAsync(client, HttpMethod.Post, "audio/stt", multipart, "Bearer", key, headers, ct);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        return new()
        {
            Text = String(raw, "text") ?? "", Language = String(raw, "language") ?? language ?? String(JsonSerializer.SerializeToElement(native), "language"),
            DurationInSeconds = Number(raw, "durationMs") is { } milliseconds ? milliseconds / 1000
                : Number(raw, "durationInSeconds") ?? Number(raw, "durationSeconds") ?? Number(raw, "duration"),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Segments = [],
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
        };
    }

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, request.ResponseFormat, request.AdditionalProperties, headers, ct);

    // The legacy edit endpoint also used text-to-image; it did not send the supplied images or mask upstream.
    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, null, request.AdditionalProperties, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, int? count, string? format,
        Dictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeMediaOptions.Read(Id, options, Fields("model", "prompt", "stream", "partial_images", "size", "image", "images", "mask"));
        NativeMediaOptions.Set(body, "model", model);
        NativeMediaOptions.Set(body, "prompt", prompt);
        if (count is { } n) NativeMediaOptions.Set(body, "n", n);
        if (!body.ContainsKey("format")) NativeMediaOptions.Set(body, "format", body.Remove("response_format", out var native) ? native :
            JsonSerializer.SerializeToElement(format ?? "b64_json"));
        var dimensions = size?.Split('x');
        if (dimensions is [var w, var h] && int.TryParse(w, out var width) && int.TryParse(h, out var height) && width > 0 && height > 0)
        {
            NativeMediaOptions.Set(body, "width", width);
            NativeMediaOptions.Set(body, "height", height);
        }
        else if (!body.ContainsKey("ratio"))
        {
            body.TryAdd("width", JsonSerializer.SerializeToElement(1024));
            body.TryAdd("height", JsonSerializer.SerializeToElement(1024));
        }
        var explicitUrls = format == "url";
        using var client = CreateClient();
        using var assets = CreateClient(Assets);
        var key = ApiKey();
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "images/generations", body, Bearer(key), headers, Json, ct);
        var data = new List<OpenAIImageData>();
        var values = new List<string>();
        var remaining = MediaLimit;
        foreach (var item in Array(Property(raw, "data")))
        {
            var value = item.ValueKind == JsonValueKind.String ? item.GetString() : String(item, "b64_json") ?? String(item, "url") ?? String(item, "image") ?? String(item, "data");
            if (string.IsNullOrWhiteSpace(value)) continue;
            values.Add(value);
            var output = new OpenAIImageData();
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                if (explicitUrls)
                {
#pragma warning disable CS0618
                    output.Url = PublicMediaDelivery.RequirePublicHttpsUri(value).AbsoluteUri;
#pragma warning restore CS0618
                }
                else (value, _) = await PublicMediaDelivery.DownloadAsync(assets, value, "image/png", remaining, ct);
            }
#pragma warning disable CS0618
            if (output.Url is null)
#pragma warning restore CS0618
            {
                var bytes = Decode(value, remaining);
                remaining -= bytes.Length;
                output.B64Json = Convert.ToBase64String(bytes);
            }
            data.Add(output);
        }
        if (data.Count == 0) throw new JsonException("Agentics did not return images.");
        return new()
        {
            Created = Property(raw, "created") is { ValueKind: JsonValueKind.Number } time && time.TryGetInt64(out var created) ? created : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Data = data, OutputFormat = String(raw, "output_format") ?? "png", Size = size,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id,
                NativeMediaOptions.SafeMediaResult(raw, key, values)), Json) }
        };
    }

    private static byte[] Decode(string value, int limit)
    {
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && value.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) is > 4 and var pos)
            value = value[(pos + 8)..];
        if (value.Length > (long)limit * 4 / 3 + 4) throw new IOException("Agentics media exceeds the inline size limit.");
        var data = Convert.FromBase64String(value);
        if (data.Length == 0 || data.Length > limit) throw new IOException("Invalid Agentics inline media size.");
        return data;
    }

    private static float? Number(JsonElement raw, string name) => Property(raw, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetSingle(out var value) && float.IsFinite(value) ? value : null;
}
