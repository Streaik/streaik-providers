using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class ApiAirforceProvider : IImageModelRoutingProvider, IStreamingImagesProvider, IStreamingSpeechProvider, ITranscriptionProvider
{
    private static readonly HashSet<string> ImageEditControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "n", "size", "quality", "images", "input_images", "mask", "stream", "partial_images" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendImageAsync(GenerationPayload(request), request.OutputFormat, request.ResponseFormat == "url", headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => EditAsync(request, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(SendImageAsync(GenerationPayload(request), request.OutputFormat, returnUrl: false, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditAsync(request, headers, ct), edit: true, ct);

    private static Dictionary<string, JsonElement> GenerationPayload(OpenAIImageGenerationRequest request)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json);
        payload.Remove("stream");
        payload.Remove("partial_images");
        payload.TryAdd("response_format", JsonSerializer.SerializeToElement("b64_json"));
        return payload;
    }

    private async Task<OpenAIImagesResponse> EditAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("ApiAirforce does not support mask-based editing.", 422);
        var inputs = new List<Dictionary<string, string>>();
        foreach (var image in request.Images ?? []) inputs.Add(ImageInput(image.ImageUrl));
        foreach (var file in request.ImageFiles ?? []) inputs.Add(ImageInput(await CompatibleImageGeneration.DataImageAsync(file, ct)));
        if (inputs.Count == 0) throw new ProviderRequestException("ApiAirforce edits require at least one reference image.");
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageEditControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        if (request.N is { } count) NativeMediaOptions.Set(payload, "n", count);
        if (request.Size is { } size) NativeMediaOptions.Set(payload, "size", size);
        if (request.Quality is { } quality) NativeMediaOptions.Set(payload, "quality", quality);
        payload.TryAdd("response_format", JsonSerializer.SerializeToElement("b64_json"));
        NativeMediaOptions.Set(payload, "input_images", inputs);
        var result = await SendImageAsync(payload, request.OutputFormat, returnUrl: false, headers, ct);
        var max = HasPrefix(request.Model, "nano-banana") ? 14 : HasPrefix(request.Model, "flux") ? 4 : int.MaxValue;
        if (inputs.Count > max)
        {
            var extra = result.AdditionalProperties ??= [];
            var warnings = Array(extra.GetValueOrDefault("warnings")).ToList();
            warnings.Add(JsonSerializer.SerializeToElement(new { type = "unsupported", feature = "files", details = $"ApiAirforce documents at most {max} reference images for this model." }));
            extra["warnings"] = JsonSerializer.SerializeToElement(warnings);
        }
        return result;
    }

    private async Task<OpenAIImagesResponse> SendImageAsync(Dictionary<string, JsonElement> payload, string? format, bool returnUrl,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, "images/generations", payload, ChatAuth(), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(body, Id, format ?? "png");
        if (!returnUrl) await InlineImagesAsync(result, ct);
        return result;
    }

    internal async Task InlineImagesAsync(OpenAIImagesResponse result, CancellationToken ct)
    {
        using var delivery = CreateClient(Assets);
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
    }

    private static Dictionary<string, string> ImageInput(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new ProviderRequestException("ApiAirforce requires an image URL or inline data.");
        if (input.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            var comma = input.IndexOf(',');
            if (comma < 0 || !input.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase) || comma == input.Length - 1)
                throw new ProviderRequestException("Invalid inline image reference.");
            return new() { ["b64_json"] = input[(comma + 1)..] };
        }
        if (!Uri.TryCreate(input, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0)
            throw new ProviderRequestException("ApiAirforce requires an HTTP(S) image URL or inline data.");
        return new() { ["url"] = url.AbsoluteUri };
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json);
        payload.Remove("stream_format");
        if (payload.Remove("language", out var language)) payload.TryAdd("language_code", language);
        var format = SpeechWire.Format(request.ResponseFormat) switch
        {
            "wav" or "wave" or "pcm" => "pcm_24000", "ulaw" or "mulaw" => "ulaw_8000", var value => value
        };
        NativeMediaOptions.Set(payload, "response_format", format);
        return SpeechWire.SendAsync(CreateClient(), Id, payload, ChatAuth(), headers, format, sse: false, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionControls);
        if (fields.Remove("language", out var selectedLanguage)) fields.TryAdd("language_code", selectedLanguage);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language_code", language);
        if (fields.Remove("timestamp_granularities[]", out var granularity) || fields.Remove("timestamp_granularities", out granularity))
        {
            fields.Remove("timestamp_granularities");
            if (granularity.ValueKind == JsonValueKind.Array) granularity = granularity.EnumerateArray().FirstOrDefault();
            if (granularity.ValueKind != JsonValueKind.Undefined) fields.TryAdd("timestamps_granularity", granularity);
        }
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, string.IsNullOrWhiteSpace(mediaType) ? "audio/mpeg" : mediaType, fileName);
        form.Add(new StringContent(model), "model");
        foreach (var (name, value) in fields)
        {
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        }
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "audio/transcriptions") { Content = form };
        ChatAuth()(outbound.Headers);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return new()
        {
            Text = String(body, "text") ?? "", Language = String(body, "language_code") ?? String(body, "language"),
            DurationInSeconds = Number(body, "audio_duration_secs") ?? Number(body, "duration"),
            Segments = Array(Property(body, "words")).Where(word => String(word, "type") is null or "word").Select(word =>
                new TranscriptionSegment { Text = String(word, "text") ?? "", StartSecond = Number(word, "start") ?? 0, EndSecond = Number(word, "end") ?? 0 }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
        };
    }

    private static double? Number(JsonElement item, string name) => Property(item, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetDouble(out var number) ? number : null;
}
