using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Kataleptic;

internal sealed partial class KatalepticProvider : IRawAudioTranscriptionProvider, ITranscriptionProvider,
    INativeAudioSpeechProvider, IStreamingSpeechProvider, IImageModelRoutingProvider, IVideoProvider, IDecisionsProvider
{
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: "json", sanitizeResponseMetadata: true);

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (bool.TryParse(request["stream"], out var stream) && stream)
            throw new ProviderRequestException("Kataleptic file transcription does not support streaming.", 422);
        return await transcription.NativeAsync(await RequireModelAsync(model, Transcription, ct), request, headers, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var canonical = await RequireModelAsync(model, Transcription, ct);
        var result = await transcription.TranscribeAsync(canonical, audio, mediaType, fileName, language, options, headers, ct);
        result.ProviderMetadata = WithRates(result.ProviderMetadata, await FindAsync(canonical, ct));
        return result;
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(model, request.EnumerateObject().ToDictionary(item => item.Name, item => item.Value), headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        var response = await SendSpeechAsync(request.Model, payload, headers, ct);
        var rates = WithRates(null, await FindAsync(request.Model, ct));
        if (rates is null) return response;
        using (response)
        {
            var result = new SpeechProviderResponse(response.Content, rates) { StatusCode = response.StatusCode };
            response.Content = null; // Transfer ownership of the binary stream to the Gateway.
            foreach (var header in response.Headers) result.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return result;
        }
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct); // The upstream sends binary audio; the Gateway owns downstream SSE framing.

    private async Task<HttpResponseMessage> SendSpeechAsync(string model, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        payload["model"] = JsonSerializer.SerializeToElement(await RequireModelAsync(model, Speech, ct));
        payload.Remove("stream_format");
        using var client = CreateClient();
        return await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(payload, options: Json), "Bearer", ApiKey(), headers, ct);
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Endpoints(await FindAsync(model, ct)).Contains(Images);

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.Model = await RequireModelAsync(request.Model, Images, ct);
        using var client = CreateClient();
        using var assets = CreateClient(Assets);
        var result = await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, assets, Id, ApiKey(), request, headers, ct, requestDefaultFormat: false);
        var current = result.AdditionalProperties?.GetValueOrDefault("providerMetadata");
        var metadata = current is { ValueKind: JsonValueKind.Object } native ? native.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : null;
        if (WithRates(metadata, await FindAsync(request.Model, ct)) is { } rates)
            (result.AdditionalProperties ??= [])["providerMetadata"] = JsonSerializer.SerializeToElement(rates);
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Kataleptic does not advertise an HTTP image edit endpoint.", 422);

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.Model = await RequireModelAsync(request.Model, DecisionsPath, ct);
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideAsync(client, "decisions", ApiKey(), request, headers, ct);
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.Model = await RequireModelAsync(request.Model, DecisionsPath, ct);
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideAsync(client, "decisions", ApiKey(), Id, request, headers, ct, sanitizeMetadata: true);
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = await RequireModelAsync(request.Model, Video, ct);
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, NativeVideoMedia.Controls);
        NativeMediaOptions.Set(payload, "model", model);
        if (request.Prompt is not null) NativeMediaOptions.Set(payload, "prompt", request.Prompt);
        if (request.Resolution is { } size) NativeVideoMedia.Default(payload, "size", size);
        if (request.Duration is { } seconds) NativeVideoMedia.Default(payload, "seconds", seconds.ToString(CultureInfo.InvariantCulture));
        if (payload.GetValueOrDefault("seconds") is { ValueKind: JsonValueKind.Number } nativeSeconds)
            payload["seconds"] = JsonSerializer.SerializeToElement(nativeSeconds.GetRawText());
        if (request.InputReferences?.Skip(1).Any() == true || request.FrameImages?.Any() == true || request.Image is not null && request.InputReferences?.Any() == true)
            throw new ProviderRequestException("Kataleptic supports a single video input reference.", 422);
        var nativeReference = payload.Remove("input_reference", out var reference) && reference.ValueKind != JsonValueKind.Null;
        var image = request.Image ?? request.InputReferences?.FirstOrDefault();
        if (image is not null && nativeReference) throw new ProviderRequestException("Specify the video input reference only once.");
        if (nativeReference && reference.ValueKind != JsonValueKind.String) throw new ProviderRequestException("input_reference must be image data or a public HTTPS URL.");
        var input = image is not null ? NativeVideoMedia.Input(image, "image", allowInline: true) : nativeReference ? reference.GetString() : null;

        using var client = CreateClient();
        var key = ApiKey();
        using var body = input is null ? (HttpContent)JsonContent.Create(payload, options: Json) : await VideoFormAsync(payload, input, ct);
        using var upstream = await SendAsync(client, HttpMethod.Post, "videos", body, "Bearer", key, headers, ct);
        var job = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var operation = String(job, "id");
        if (!NativeVideoMedia.ValidId(operation)) throw new JsonException("Invalid Kataleptic video job ID.");
        return new() { Operation = operation!, ProviderMetadata = WithRates(VideoMetadata(job, key), await FindAsync(model, ct)),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) } };
    }

    private async Task<MultipartFormDataContent> VideoFormAsync(Dictionary<string, JsonElement> payload, string input, CancellationToken ct)
    {
        if (!input.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            using var delivery = CreateClient(Assets);
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, input, "image/png", 25 * 1024 * 1024, ct);
            input = $"data:{mime};base64,{data}";
        }
        if (!new[] { "image/png", "image/jpeg", "image/webp" }.Any(type => input.StartsWith($"data:{type};base64,", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("Kataleptic video input_reference must be PNG, JPEG, or WebP.", 422);
        var form = new MultipartFormDataContent();
        try
        {
            AddFields(form, ToObject(payload));
            AddDataImage(form, "input_reference", input);
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!NativeVideoMedia.ValidId(operation)) throw new ProviderRequestException("Invalid Kataleptic video job ID.");
        using var client = CreateClient();
        var path = $"videos/{Uri.EscapeDataString(operation)}";
        var key = ApiKey();
        using var upstream = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        VideoOperationStatusResult result = String(body, "status") switch
        {
            "queued" or "pending" or "processing" or "in_progress" => new VideoOperationPendingResult(),
            "completed" => await DownloadVideoAsync(),
            "failed" or "cancelled" or "canceled" => new VideoOperationErrorResult { Error = NativeVideoMedia.Failure(body, key, "Kataleptic video generation failed.") },
            _ => throw new JsonException("Unexpected Kataleptic video status.")
        };
        result.ProviderMetadata = VideoMetadata(body, key);
        result.Response = new() { ModelId = String(body, "model") ?? "", Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) };
        return result;

        async Task<VideoOperationCompletedResult> DownloadVideoAsync()
        {
            using var content = await SendAsync(client, HttpMethod.Get, path + "/content", null, "Bearer", key, headers, ct);
            if (content.Content.Headers.ContentType?.MediaType is not (null or "application/octet-stream" or "video/mp4"))
                throw new JsonException("Kataleptic did not return MP4 content.");
            await using var stream = await content.Content.ReadAsStreamAsync(ct);
            return NativeVideoMedia.Completed(await BoundedBase64Async(stream, NativeVideoMedia.InlineLimit, ct), "video/mp4");
        }
    }

    private static Dictionary<string, JsonElement> VideoMetadata(JsonElement body, string key)
        => NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(body, key));

    private static Dictionary<string, JsonElement>? WithRates(Dictionary<string, JsonElement>? metadata, JsonElement model)
    {
        var prices = Property(model, "pricing");
        if (prices.ValueKind != JsonValueKind.Object) return metadata;
        metadata ??= new(StringComparer.Ordinal);
        var existing = metadata.GetValueOrDefault(Id);
        var fields = existing.ValueKind == JsonValueKind.Object ? existing.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : new(StringComparer.Ordinal);
        fields["catalog_pricing"] = JsonSerializer.SerializeToElement(new { currency = "USD", rates = prices });
        metadata[Id] = JsonSerializer.SerializeToElement(fields);
        return metadata;
    }
}
